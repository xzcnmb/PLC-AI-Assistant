using System.Security.Cryptography;
using System.Text;

namespace PlcMcp.Engineering.Inovance;

/// <summary>Raised when a caller-supplied path violates the InoProShop workspace containment policy.</summary>
internal sealed class InoProShopPathRejectedException : Exception
{
    public InoProShopPathRejectedException(string reason) : base(reason) { }
}

/// <summary>
/// Self-contained, contract-shaped replacement for the shared <c>ReuseWorkspace</c> (owned by another
/// agent, Inovance/Workspace) restricted to what the InoProShop backend needs:
/// <list type="bullet">
/// <item><c>ResolveReadFile</c> — a source <c>.project</c> file inside the workspace, existing, not a link,</item>
/// <item><c>ResolveNewDirectory</c> — a fresh working-copy directory inside the workspace and outside the source,</item>
/// <item><c>ResolveProjectChild</c> — an <c>outputPath</c> that must stay inside the working copy,</item>
/// <item><c>CaptureDirectory</c>/<c>VerifyUnchanged</c> — byte-exact source snapshots before and after an IDE run,</item>
/// <item><c>CopyDirectory</c>/<c>CopySingleFile</c> — working-copy creation that never overwrites and never recurses
/// into the configured state root.</item>
/// </list>
/// Every path is re-anchored through <see cref="Path.GetFullPath(string)"/> and re-checked for containment,
/// textual traversal and reparse points; nothing outside the workspace root is ever read or written.
/// </summary>
internal sealed class InoProShopWorkspaceGuard
{
    private const char Separator = '/';

    /// <summary>Guard rail against pathological copies (a build tree, not a disk image).</summary>
    public const int MaxCopyFiles = 20_000;

    /// <summary>Guard rail against pathological copies; exceeding it fails closed instead of filling the disk.</summary>
    public const long MaxCopyBytes = 2L * 1024 * 1024 * 1024;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly string _root;

    public InoProShopWorkspaceGuard(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            throw new InoProShopPathRejectedException("workspace root is not configured");

        string full;
        try
        {
            full = Path.GetFullPath(workspaceRoot.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InoProShopPathRejectedException("workspace root is not a valid path: " + ex.Message);
        }

        _root = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(_root))
            throw new InoProShopPathRejectedException("workspace root does not exist: " + _root);
        if (IsReparsePoint(_root))
            throw new InoProShopPathRejectedException("workspace root is a reparse point: " + _root);

        var driveRoot = Path.GetPathRoot(_root)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (driveRoot is not null && string.Equals(_root, driveRoot, PathComparison))
            throw new InoProShopPathRejectedException("workspace root must not be a drive root: " + _root);
    }

    public string Root => _root;

    public bool IsWorkspaceRoot(string directory)
    {
        try
        {
            var full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(full, _root, PathComparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Subtrees that must never be snapshotted or copied into a working copy: the configured state root
    /// when it sits inside the source directory (job state is not project content).
    /// </summary>
    public IReadOnlyList<string> BuildExclusions(string sourceDirectory, string? stateRoot)
    {
        var exclusions = new List<string>();
        if (string.IsNullOrWhiteSpace(stateRoot))
            return exclusions;

        string stateFull;
        try
        {
            stateFull = Path.GetFullPath(stateRoot.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return exclusions;
        }

        var sourceFull = Path.GetFullPath(sourceDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (IsStrictlyWithin(stateFull, sourceFull))
            exclusions.Add(stateFull);

        return exclusions;
    }

    // --------------------------------------------------------------------- resolution

    /// <summary>Resolve an existing source file inside the workspace (never a directory, never a link).</summary>
    public string ResolveReadFile(string input)
    {
        var full = Anchor(input);
        if (Directory.Exists(full))
            throw new InoProShopPathRejectedException("source path is a directory, a .project file is required: " + input);
        if (!File.Exists(full))
            throw new InoProShopPathRejectedException("source project file does not exist: " + input);
        if (IsReparsePoint(full))
            throw new InoProShopPathRejectedException("source project file is a reparse point: " + input);
        return full;
    }

    /// <summary>Resolve a fresh working-copy directory: inside the workspace, absent, and disjoint from every source.</summary>
    public string ResolveNewDirectory(string input, IReadOnlyCollection<string> sourceAbsPaths)
    {
        var full = Anchor(input);
        if (Directory.Exists(full) || File.Exists(full))
            throw new InoProShopPathRejectedException("destination already exists and is never overwritten: " + input);
        if (IsReparsePoint(full))
            throw new InoProShopPathRejectedException("destination is a reparse point: " + input);

        foreach (var source in sourceAbsPaths)
        {
            var sourceFull = Path.GetFullPath(source)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(full, sourceFull, PathComparison) ||
                IsStrictlyWithin(full, sourceFull) ||
                IsStrictlyWithin(sourceFull, full))
            {
                throw new InoProShopPathRejectedException("destination overlaps the source project: " + input);
            }
        }

        return full;
    }

    /// <summary>Resolve an operation output path that must stay inside the (already validated) working copy.</summary>
    public string ResolveProjectChild(string workingRoot, string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new InoProShopPathRejectedException("outputPath is empty");
        if (input.IndexOf('\0') >= 0)
            throw new InoProShopPathRejectedException("outputPath contains a null byte");
        if (HasTraversalSegment(input))
            throw new InoProShopPathRejectedException("outputPath contains traversal: " + input);

        var rootFull = Path.GetFullPath(workingRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        string full;
        try
        {
            full = Path.IsPathFullyQualified(input)
                ? Path.GetFullPath(input)
                : Path.GetFullPath(Path.Combine(rootFull, input));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InoProShopPathRejectedException("outputPath is not a valid path: " + ex.Message);
        }

        if (!IsStrictlyWithin(full, rootFull))
            throw new InoProShopPathRejectedException("outputPath must stay inside the working copy: " + input);

        return full;
    }

    private string Anchor(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new InoProShopPathRejectedException("path argument is empty");
        if (input.IndexOf('\0') >= 0)
            throw new InoProShopPathRejectedException("path argument contains a null byte");
        if (HasTraversalSegment(input))
            throw new InoProShopPathRejectedException("path argument contains traversal: " + input);

        string combined = Path.IsPathRooted(input) ? input : Path.Combine(_root, input);
        string full;
        try
        {
            full = Path.GetFullPath(combined)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InoProShopPathRejectedException("path argument is not a valid path: " + ex.Message);
        }

        if (!IsStrictlyWithin(full, _root))
            throw new InoProShopPathRejectedException("path escapes the workspace root: " + input);

        // Every existing ancestor between the root and the target must be a real, non-reparse directory.
        var probe = full;
        while (!string.IsNullOrEmpty(probe) && probe.Length > _root.Length)
        {
            if (Directory.Exists(probe) && IsReparsePoint(probe))
                throw new InoProShopPathRejectedException("path crosses a reparse point: " + input);
            var parent = Path.GetDirectoryName(probe);
            if (string.IsNullOrEmpty(parent)) break;
            probe = parent;
        }

        return full;
    }

    // --------------------------------------------------------------------- snapshots

    /// <summary>Capture a byte-exact snapshot of a directory tree, skipping excluded subtrees.</summary>
    public ReuseDirectorySnapshot CaptureDirectory(
        string directory,
        IReadOnlyList<string>? excludedRoots = null,
        CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(directory);
        var files = new List<ReuseFileEntry>();

        foreach (var file in EnumerateFiles(root, excludedRoots ?? Array.Empty<string>(), cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(file);
            files.Add(new ReuseFileEntry(
                Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, Separator),
                info.Length,
                Sha256File(file)));
        }

        files.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return new ReuseDirectorySnapshot(root, files, AggregateDigest(files));
    }

    /// <summary>True when the directory still matches the earlier snapshot exactly (source untouched).</summary>
    public bool VerifyUnchanged(
        ReuseDirectorySnapshot before,
        string directory,
        IReadOnlyList<string>? excludedRoots = null,
        CancellationToken cancellationToken = default)
    {
        var now = CaptureDirectory(directory, excludedRoots, cancellationToken);
        if (!string.Equals(now.Root, before.Root, PathComparison))
            return false;
        if (now.Files.Count != before.Files.Count)
            return false;
        for (int i = 0; i < now.Files.Count; i++)
        {
            var a = before.Files[i];
            var b = now.Files[i];
            if (!string.Equals(a.RelativePath, b.RelativePath, StringComparison.Ordinal) ||
                a.Length != b.Length ||
                !string.Equals(a.Sha256, b.Sha256, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return string.Equals(now.Sha256, before.Sha256, StringComparison.Ordinal);
    }

    // --------------------------------------------------------------------- working copies

    /// <summary>
    /// Copy a source directory into a fresh destination, skipping excluded subtrees, then verify the copy
    /// byte-for-byte against the source snapshot. The destination must not exist yet.
    /// </summary>
    public ReuseDirectorySnapshot CopyDirectory(
        string source,
        string destination,
        IReadOnlyList<string>? excludedRoots = null,
        CancellationToken cancellationToken = default)
    {
        var exclusions = excludedRoots ?? Array.Empty<string>();
        var sourceSnapshot = CaptureDirectory(source, exclusions, cancellationToken);

        var destFull = CreateFreshDirectory(destination);

        foreach (var file in EnumerateFiles(source, exclusions, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destFull, relative);
            if (!IsStrictlyWithin(target, destFull))
                throw new InoProShopPathRejectedException("copy target escapes the destination: " + relative);

            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            File.Copy(file, target, overwrite: false);
        }

        var destSnapshot = CaptureDirectory(destFull, null, cancellationToken);
        VerifyCopyFidelity(sourceSnapshot, destSnapshot);
        return destSnapshot;
    }

    /// <summary>
    /// Copy a single required project file into a fresh destination. Used when the source project sits
    /// directly in the workspace root, where a recursive copy would pull in unrelated projects and state.
    /// </summary>
    public ReuseDirectorySnapshot CopySingleFile(
        string sourceFile,
        string destination,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(sourceFile))
            throw new InoProShopPathRejectedException("source project file does not exist: " + sourceFile);

        var sourceSha = Sha256File(sourceFile);
        var destFull = CreateFreshDirectory(destination);
        var target = Path.Combine(destFull, Path.GetFileName(sourceFile));
        if (!IsStrictlyWithin(target, destFull))
            throw new InoProShopPathRejectedException("copy target escapes the destination");

        File.Copy(sourceFile, target, overwrite: false);
        if (!string.Equals(Sha256File(target), sourceSha, StringComparison.Ordinal))
            throw new InoProShopPathRejectedException("working-copy project hash does not match the source");

        return CaptureDirectory(destFull, null, cancellationToken);
    }

    private string CreateFreshDirectory(string destination)
    {
        var destFull = Path.GetFullPath(destination)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Directory.Exists(destFull) || File.Exists(destFull))
            throw new InoProShopPathRejectedException("destination already exists and is never overwritten: " + destination);

        Directory.CreateDirectory(destFull);
        return destFull;
    }

    private static void VerifyCopyFidelity(ReuseDirectorySnapshot source, ReuseDirectorySnapshot copy)
    {
        if (source.Files.Count != copy.Files.Count)
        {
            throw new InoProShopPathRejectedException(
                $"working copy file count mismatch (source {source.Files.Count}, copy {copy.Files.Count})");
        }

        for (int i = 0; i < source.Files.Count; i++)
        {
            var a = source.Files[i];
            var b = copy.Files[i];
            if (!string.Equals(a.RelativePath, b.RelativePath, StringComparison.Ordinal) ||
                a.Length != b.Length ||
                !string.Equals(a.Sha256, b.Sha256, StringComparison.Ordinal))
            {
                throw new InoProShopPathRejectedException(
                    "working copy content mismatch at '" + a.RelativePath + "'");
            }
        }
    }

    // --------------------------------------------------------------------- helpers

    private static IEnumerable<string> EnumerateFiles(
        string root,
        IReadOnlyList<string> excludedRoots,
        CancellationToken cancellationToken)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        int count = 0;
        long bytes = 0;

        while (stack.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = stack.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsExcluded(entry, excludedRoots))
                    continue;
                if (IsReparsePoint(entry))
                    throw new InoProShopPathRejectedException("reparse point inside source tree: " + entry);

                if (Directory.Exists(entry))
                {
                    stack.Push(entry);
                }
                else if (File.Exists(entry))
                {
                    if (++count > MaxCopyFiles)
                        throw new InoProShopPathRejectedException(
                            $"source tree exceeds the {MaxCopyFiles} file working-copy limit");
                    bytes += new FileInfo(entry).Length;
                    if (bytes > MaxCopyBytes)
                        throw new InoProShopPathRejectedException(
                            $"source tree exceeds the {MaxCopyBytes} byte working-copy limit");
                    yield return entry;
                }
            }
        }
    }

    private static bool IsExcluded(string candidate, IReadOnlyList<string> excludedRoots)
    {
        if (excludedRoots.Count == 0)
            return false;

        string full;
        try
        {
            full = Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        foreach (var excluded in excludedRoots)
        {
            if (string.Equals(full, excluded, PathComparison) || IsStrictlyWithin(full, excluded))
                return true;
        }
        return false;
    }

    private static bool IsStrictlyWithin(string candidate, string root)
    {
        var normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return candidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, PathComparison) ||
               candidate.StartsWith(normalizedRoot + Path.AltDirectorySeparatorChar, PathComparison);
    }

    private static bool HasTraversalSegment(string input)
    {
        foreach (var segment in input.Split('/', '\\'))
        {
            if (segment == "..")
                return true;
        }
        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
        }
        catch
        {
            return false;
        }
    }

    private static string AggregateDigest(IReadOnlyList<ReuseFileEntry> files)
    {
        var builder = new StringBuilder();
        foreach (var file in files)
            builder.Append(file.RelativePath).Append(':').Append(file.Length).Append(':').Append(file.Sha256).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
