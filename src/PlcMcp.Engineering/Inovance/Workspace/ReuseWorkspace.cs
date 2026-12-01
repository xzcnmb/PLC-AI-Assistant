using System.Buffers;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Constrained directory working-copy, snapshot and verification helper shared by the Inovance reuse
/// backends. Every path is absolutized and must stay inside <see cref="Root"/>; reparse points
/// (symbolic links, junctions) are rejected; new targets must not exist yet. Nothing in this type starts
/// an IDE, a compiler or a PLC connection, and no snapshot proves that a project was compiled.
/// </summary>
/// <remarks>
/// Ancestors of <see cref="Root"/> are trusted (the caller selected the workspace root); <see cref="Root"/>
/// itself and everything below it are checked. File attributes (ReadOnly/Hidden/System) and hard links are
/// not preserved or detected: content is copied byte for byte and the recorded hashes cover content only.
/// </remarks>
public sealed class ReuseWorkspace
{
    /// <summary>Default maximum number of files a snapshot may contain.</summary>
    public const int DefaultMaxFiles = 20000;

    /// <summary>Default maximum number of bytes a snapshot may contain.</summary>
    public const long DefaultMaxTotalBytes = 512L * 1024 * 1024;

    internal const int IoBufferSize = 81920;

    /// <summary>Absolute, normalized workspace root. Created when it does not exist yet.</summary>
    public string Root { get; }

    /// <summary>Maximum number of files accepted by <see cref="CaptureDirectoryAsync"/>.</summary>
    public int MaxFiles { get; }

    /// <summary>Maximum number of bytes accepted by <see cref="CaptureDirectoryAsync"/>.</summary>
    public long MaxTotalBytes { get; }

    public ReuseWorkspace(string root)
        : this(root, DefaultMaxFiles, DefaultMaxTotalBytes)
    {
    }

    public ReuseWorkspace(string root, int maxFiles, long maxTotalBytes)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("Workspace root cannot be empty.", nameof(root));
        }

        if (!Path.IsPathFullyQualified(root))
        {
            throw new ArgumentException($"Workspace root '{root}' must be a fully qualified path.", nameof(root));
        }

        if (maxFiles <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFiles), maxFiles, "The snapshot file limit must be positive.");
        }

        if (maxTotalBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTotalBytes), maxTotalBytes, "The snapshot byte limit must be positive.");
        }

        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        MaxFiles = maxFiles;
        MaxTotalBytes = maxTotalBytes;

        if (Directory.Exists(Root))
        {
            EnsureNoLink(Root);
        }
        else
        {
            if (File.Exists(Root))
            {
                throw new IOException($"Workspace root '{Root}' is an existing file.");
            }

            Directory.CreateDirectory(Root);
        }
    }

    /// <summary>
    /// Resolves an existing-or-future path for reading. Relative paths are resolved against <see cref="Root"/>;
    /// the result must stay inside <see cref="Root"/> and must not traverse a link or reparse point.
    /// </summary>
    public string ResolveReadPath(string path)
    {
        var fullPath = ToAbsolute(path);
        if (!WorkspacePathRules.IsSameOrChild(Root, fullPath))
        {
            throw new UnauthorizedAccessException($"Path '{path}' escapes workspace root '{Root}'.");
        }

        EnsureNoLink(fullPath);
        return fullPath;
    }

    /// <summary>
    /// Resolves a path that the caller is about to create. Same rules as <see cref="ResolveReadPath"/> plus:
    /// the path must be a strict child of <see cref="Root"/> and must not exist yet.
    /// </summary>
    public string ResolveNewPath(string path)
    {
        var fullPath = ToAbsolute(path);
        if (!WorkspacePathRules.IsSameOrChild(Root, fullPath))
        {
            throw new UnauthorizedAccessException($"Path '{path}' escapes workspace root '{Root}'.");
        }

        if (string.Equals(fullPath, Root, WorkspacePathRules.Comparison))
        {
            throw new UnauthorizedAccessException($"Path '{path}' resolves to the workspace root itself; a new child path is required.");
        }

        EnsureNoLink(fullPath);

        if (File.Exists(fullPath) || Directory.Exists(fullPath))
        {
            throw new IOException($"Path '{fullPath}' already exists; existing files are never overwritten.");
        }

        return fullPath;
    }

    /// <summary>
    /// Captures a directory as an ordered snapshot of relative path, length and SHA-256 plus a deterministic
    /// directory digest. Reparse points are rejected and <see cref="MaxFiles"/>/<see cref="MaxTotalBytes"/> are
    /// enforced; exceeding them fails closed instead of producing a partial snapshot.
    /// </summary>
    public Task<ReuseDirectorySnapshot> CaptureDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        var fullPath = ResolveReadPath(path);
        return CaptureCoreAsync(fullPath, cancellationToken);
    }

    /// <summary>
    /// Copies a directory tree byte for byte into a new, non-overlapping destination inside the workspace,
    /// then verifies that the copy matches the source and that the source itself did not change while copying.
    /// A failed or cancelled copy is removed again on a best-effort basis.
    /// </summary>
    public async Task<ReuseDirectorySnapshot> CopyDirectoryAsync(string source, string destination, CancellationToken cancellationToken = default)
    {
        var sourceFullPath = ResolveReadPath(source);
        var destinationFullPath = ResolveNewPath(destination);

        if (!Directory.Exists(sourceFullPath))
        {
            throw new DirectoryNotFoundException($"Source directory not found: '{sourceFullPath}'.");
        }

        if (WorkspacePathRules.IsSameOrChild(sourceFullPath, destinationFullPath) ||
            WorkspacePathRules.IsSameOrChild(destinationFullPath, sourceFullPath))
        {
            throw new IOException($"Destination '{destinationFullPath}' overlaps source '{sourceFullPath}'; the working copy must be created outside the source tree.");
        }

        var before = await CaptureCoreAsync(sourceFullPath, cancellationToken).ConfigureAwait(false);

        Directory.CreateDirectory(destinationFullPath);
        try
        {
            var directories = new List<string>();
            var files = new List<string>();
            CollectTree(sourceFullPath, directories, files, cancellationToken);

            directories.Sort(StringComparer.Ordinal);
            files.Sort(StringComparer.Ordinal);

            foreach (var relativeDirectory in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.Combine(destinationFullPath, WorkspacePathRules.ToPlatformRelative(relativeDirectory)));
            }

            foreach (var relativeFile in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourceFile = Path.Combine(sourceFullPath, WorkspacePathRules.ToPlatformRelative(relativeFile));
                var destinationFile = Path.Combine(destinationFullPath, WorkspacePathRules.ToPlatformRelative(relativeFile));
                var parentDirectory = Path.GetDirectoryName(destinationFile);
                if (!string.IsNullOrEmpty(parentDirectory))
                {
                    Directory.CreateDirectory(parentDirectory);
                }

                await CopyFileAsync(sourceFile, destinationFile, cancellationToken).ConfigureAwait(false);
            }

            var copy = await CaptureCoreAsync(destinationFullPath, cancellationToken).ConfigureAwait(false);
            var copyDifferences = DescribeDifferences(before.Files, copy.Files);
            if (copyDifferences.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Working copy '{destinationFullPath}' does not match source '{sourceFullPath}': {string.Join("; ", copyDifferences)}");
            }

            var after = await CaptureCoreAsync(sourceFullPath, cancellationToken).ConfigureAwait(false);
            var sourceDifferences = DescribeDifferences(before.Files, after.Files);
            if (sourceDifferences.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Source directory '{sourceFullPath}' changed while the working copy was being created: {string.Join("; ", sourceDifferences)}");
            }

            return copy;
        }
        catch
        {
            WorkspacePathRules.TryDeleteDirectory(destinationFullPath);
            throw;
        }
    }

    /// <summary>
    /// Re-captures <paramref name="snapshot"/>.Root and requires every recorded path, length and hash to still
    /// match. Also rejects a snapshot record whose own directory hash is inconsistent with its entries.
    /// </summary>
    public async Task VerifyAsync(ReuseDirectorySnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(snapshot.Files);

        var declaredFiles = snapshot.Files.OrderBy(static file => file.RelativePath, StringComparer.Ordinal).ToList();
        var declaredHash = WorkspaceDigest.ComputeDirectoryHash(declaredFiles);
        if (!string.Equals(declaredHash, snapshot.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Snapshot for '{snapshot.Root}' is internally inconsistent: recorded directory hash '{snapshot.Sha256}' does not match its file entries ('{declaredHash}').");
        }

        var rootFullPath = ResolveReadPath(snapshot.Root);
        var current = await CaptureCoreAsync(rootFullPath, cancellationToken).ConfigureAwait(false);

        var differences = DescribeDifferences(declaredFiles, current.Files);
        if (differences.Count > 0)
        {
            throw new InvalidOperationException(
                $"Directory '{rootFullPath}' changed since the snapshot was captured: {string.Join("; ", differences)}");
        }

        if (!string.Equals(current.Sha256, snapshot.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Directory hash of '{rootFullPath}' changed since the snapshot was captured (expected '{snapshot.Sha256}', actual '{current.Sha256}').");
        }
    }

    private async Task<ReuseDirectorySnapshot> CaptureCoreAsync(string rootFullPath, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(rootFullPath))
        {
            throw new DirectoryNotFoundException($"Directory not found: '{rootFullPath}'.");
        }

        var files = new List<ReuseFileEntry>();
        long totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(rootFullPath);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();

            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (DirectoryNotFoundException)
            {
                throw new IOException($"Directory '{directory}' disappeared while it was being captured.");
            }

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(entry);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    throw new IOException($"Entry '{entry}' disappeared while the directory was being captured.");
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new UnauthorizedAccessException(
                        $"Entry '{entry}' is a reparse point; symbolic links and junctions are not allowed inside the reuse workspace.");
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(entry);
                    continue;
                }

                if ((attributes & FileAttributes.Device) != 0)
                {
                    throw new IOException($"Entry '{entry}' is a device; only regular files can be captured.");
                }

                if (files.Count >= MaxFiles)
                {
                    throw new IOException($"Directory '{rootFullPath}' exceeds the snapshot file limit of {MaxFiles} files.");
                }

                var relativePath = WorkspacePathRules.ToPosixRelative(Path.GetRelativePath(rootFullPath, entry));
                long declaredLength;
                try
                {
                    declaredLength = new FileInfo(entry).Length;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    throw new IOException($"File '{entry}' disappeared while the directory was being captured.");
                }

                if (totalBytes + declaredLength > MaxTotalBytes)
                {
                    throw new IOException($"Directory '{rootFullPath}' exceeds the snapshot byte limit of {MaxTotalBytes} bytes.");
                }

                string sha256;
                long actualLength;
                try
                {
                    (sha256, actualLength) = await WorkspaceDigest.HashFileAsync(entry, cancellationToken).ConfigureAwait(false);
                }
                catch (FileNotFoundException)
                {
                    throw new IOException($"File '{entry}' disappeared while the directory was being captured.");
                }

                if (actualLength != declaredLength)
                {
                    throw new IOException($"File '{entry}' changed while it was being captured (length {declaredLength} -> {actualLength}).");
                }

                totalBytes += actualLength;
                if (totalBytes > MaxTotalBytes)
                {
                    throw new IOException($"Directory '{rootFullPath}' exceeds the snapshot byte limit of {MaxTotalBytes} bytes.");
                }

                files.Add(new ReuseFileEntry(relativePath, actualLength, sha256));
            }
        }

        files.Sort(static (left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
        return new ReuseDirectorySnapshot(rootFullPath, files, WorkspaceDigest.ComputeDirectoryHash(files));
    }

    private void CollectTree(string rootFullPath, List<string> directories, List<string> files, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(rootFullPath);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();

            foreach (var entry in Directory.GetFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();

                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(entry);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    throw new IOException($"Entry '{entry}' disappeared while the working copy was being created.");
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new UnauthorizedAccessException(
                        $"Entry '{entry}' is a reparse point; symbolic links and junctions cannot be copied into a working copy.");
                }

                var relativePath = WorkspacePathRules.ToPosixRelative(Path.GetRelativePath(rootFullPath, entry));

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    directories.Add(relativePath);
                    pending.Push(entry);
                    continue;
                }

                if (files.Count >= MaxFiles)
                {
                    throw new IOException($"Source directory '{rootFullPath}' exceeds the working copy file limit of {MaxFiles} files.");
                }

                files.Add(relativePath);
            }
        }
    }

    private static async Task CopyFileAsync(string sourceFile, string destinationFile, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(IoBufferSize);
        try
        {
            await using (var input = new FileStream(
                sourceFile,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                IoBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(
                destinationFile,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                IoBufferSize,
                FileOptions.Asynchronous))
            {
                while (true)
                {
                    var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                File.SetLastWriteTimeUtc(destinationFile, File.GetLastWriteTimeUtc(sourceFile));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Timestamp preservation is best effort; content identity is what the snapshot records.
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static List<string> DescribeDifferences(IReadOnlyList<ReuseFileEntry> expected, IReadOnlyList<ReuseFileEntry> actual)
    {
        var differences = new List<string>();
        var expectedMap = BuildFileMap(expected, "snapshot");
        var actualMap = BuildFileMap(actual, "captured directory");

        foreach (var (relativePath, entry) in expectedMap)
        {
            if (!actualMap.TryGetValue(relativePath, out var current))
            {
                differences.Add($"missing '{relativePath}'");
                continue;
            }

            if (current.Length != entry.Length)
            {
                differences.Add($"length changed for '{relativePath}' ({entry.Length} -> {current.Length})");
            }
            else if (!string.Equals(current.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                differences.Add($"content changed for '{relativePath}'");
            }
        }

        foreach (var relativePath in actualMap.Keys)
        {
            if (!expectedMap.ContainsKey(relativePath))
            {
                differences.Add($"added '{relativePath}'");
            }
        }

        differences.Sort(StringComparer.Ordinal);
        return differences;
    }

    private static Dictionary<string, ReuseFileEntry> BuildFileMap(IReadOnlyList<ReuseFileEntry> files, string origin)
    {
        var map = new Dictionary<string, ReuseFileEntry>(files.Count, StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (!map.TryAdd(file.RelativePath, file))
            {
                throw new InvalidOperationException($"Duplicate relative path '{file.RelativePath}' in the {origin}.");
            }
        }

        return map;
    }

    private string ToAbsolute(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path cannot be empty.", nameof(path));
        }

        string candidate;
        if (Path.IsPathFullyQualified(path))
        {
            candidate = path;
        }
        else
        {
            if (path[0] == Path.DirectorySeparatorChar || path[0] == Path.AltDirectorySeparatorChar)
            {
                throw new UnauthorizedAccessException(
                    $"Path '{path}' is rooted but not fully qualified; only workspace-relative or fully qualified paths are accepted.");
            }

            candidate = Path.Combine(Root, path);
        }

        string fullPath;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"Path '{path}' is not a valid file system path.", nameof(path), ex);
        }

        if (fullPath.IndexOf(':', 2) >= 0)
        {
            throw new UnauthorizedAccessException(
                $"Path '{path}' contains an alternate data stream or an unexpected drive separator.");
        }

        return fullPath;
    }

    private void EnsureNoLink(string fullPath)
    {
        var current = fullPath;
        while (!string.IsNullOrEmpty(current) && WorkspacePathRules.IsSameOrChild(Root, current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(current);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    throw new IOException($"Entry '{current}' disappeared while the path was being resolved.");
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new UnauthorizedAccessException(
                        $"Path '{fullPath}' traverses reparse point '{current}'; symbolic links and junctions are not allowed inside the reuse workspace.");
                }
            }
            else
            {
                var linkTarget = TryGetLinkTarget(current);
                if (linkTarget is not null)
                {
                    throw new UnauthorizedAccessException(
                        $"Path '{fullPath}' traverses dangling link '{current}' -> '{linkTarget}'.");
                }
            }

            if (string.Equals(current, Root, WorkspacePathRules.Comparison))
            {
                break;
            }

            current = Path.GetDirectoryName(current);
        }
    }

    private static string? TryGetLinkTarget(string path)
    {
        try
        {
            var fileTarget = new FileInfo(path).LinkTarget;
            if (!string.IsNullOrEmpty(fileTarget))
            {
                return fileTarget;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Treat unreadable link metadata as "no link"; existence checks above already failed closed.
        }

        try
        {
            var directoryTarget = new DirectoryInfo(path).LinkTarget;
            if (!string.IsNullOrEmpty(directoryTarget))
            {
                return directoryTarget;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // See above.
        }

        return null;
    }
}
