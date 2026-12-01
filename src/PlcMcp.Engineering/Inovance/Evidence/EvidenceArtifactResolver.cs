using System.Security.Cryptography;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Resolves report-supplied paths inside a single artifact root and re-hashes the bytes on disk.
/// Upstream paths are never trusted: traversal, drive/stream syntax, links/junctions and any
/// resolution outside the root are rejected, and every artifact is measured again instead of
/// being taken from the report.
/// </summary>
internal sealed class EvidenceArtifactResolver
{
    private const int MaxPathLength = 512;
    private const int HashBufferSize = 128 * 1024;

    private readonly string _root;
    private readonly string _rootWithSeparator;
    private readonly StringComparison _comparison;

    private EvidenceArtifactResolver(string root, StringComparison comparison)
    {
        _root = root;
        _rootWithSeparator = root + Path.DirectorySeparatorChar;
        _comparison = comparison;
    }

    public string Root => _root;

    public static EvidenceArtifactResolver Create(string artifactRoot)
    {
        if (string.IsNullOrWhiteSpace(artifactRoot))
        {
            throw new EvidenceFailure("artifact_root_invalid", "artifactRoot is required");
        }

        string root;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(artifactRoot.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new EvidenceFailure("artifact_root_invalid", ex.Message);
        }

        if (!Directory.Exists(root))
        {
            throw new EvidenceFailure("artifact_root_missing", $"artifactRoot does not exist: {root}");
        }

        if (IsReparsePoint(root))
        {
            throw new EvidenceFailure("artifact_root_link", "artifactRoot is a link or junction");
        }

        return new EvidenceArtifactResolver(
            root,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    public string ResolveDirectory(string reportedPath, string fieldName)
    {
        var full = Resolve(reportedPath, fieldName);
        if (!Directory.Exists(full))
        {
            throw new EvidenceFailure("artifact_missing", $"{fieldName} directory does not exist: {Relative(full)}");
        }

        return full;
    }

    public string ResolveFile(string reportedPath, string fieldName)
    {
        var full = Resolve(reportedPath, fieldName);
        if (!File.Exists(full))
        {
            throw new EvidenceFailure("artifact_missing", $"{fieldName} file does not exist: {Relative(full)}");
        }

        return full;
    }

    /// <summary>
    /// True when <paramref name="candidate"/> is strictly inside <paramref name="directory"/>.
    /// Both paths must already have been resolved through <see cref="ResolveDirectory"/>.
    /// </summary>
    public bool Contains(string directory, string candidate)
    {
        if (string.Equals(directory, candidate, _comparison))
        {
            return false;
        }

        return candidate.StartsWith(directory + Path.DirectorySeparatorChar, _comparison);
    }

    /// <summary>
    /// Re-hashes one artifact and checks it against the report. Fails closed when the file is
    /// empty, oversized, changing underneath the read (half-written), or when the reported
    /// length/hash does not match the bytes actually on disk.
    /// </summary>
    public async Task<ReuseArtifact> HashAsync(
        string reportedPath,
        string fieldName,
        long? expectedLength,
        string? expectedSha256,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var full = ResolveFile(reportedPath, fieldName);
        var relative = Relative(full);

        long declaredLength;
        DateTime declaredWriteTime;
        try
        {
            var before = new FileInfo(full);
            declaredLength = before.Length;
            declaredWriteTime = before.LastWriteTimeUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new EvidenceFailure("artifact_unreadable", $"{fieldName} {relative}: {ex.Message}");
        }

        if (declaredLength <= 0)
        {
            throw new EvidenceFailure("artifact_empty", $"{fieldName} {relative} is empty");
        }

        if (declaredLength > EvidenceJson.MaxArtifactBytes)
        {
            throw new EvidenceFailure(
                "artifact_too_large",
                $"{fieldName} {relative} is {declaredLength} bytes, limit is {EvidenceJson.MaxArtifactBytes}");
        }

        if (expectedLength is { } expected && expected != declaredLength)
        {
            throw new EvidenceFailure(
                "artifact_length_mismatch",
                $"{fieldName} {relative}: report declares {expected} bytes, file has {declaredLength}");
        }

        string actualSha256;
        long readBytes;
        try
        {
            await using var stream = new FileStream(
                full,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                HashBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[HashBufferSize];
            readBytes = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                readBytes += read;
                if (readBytes > EvidenceJson.MaxArtifactBytes)
                {
                    throw new EvidenceFailure("artifact_too_large", $"{fieldName} {relative} exceeds {EvidenceJson.MaxArtifactBytes} bytes");
                }

                hasher.AppendData(buffer, 0, read);
            }

            if (stream.Length != declaredLength || readBytes != declaredLength)
            {
                throw new EvidenceFailure(
                    "artifact_changed",
                    $"{fieldName} {relative} changed while being read ({declaredLength} declared, {readBytes} read)");
            }

            actualSha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new EvidenceFailure("artifact_unreadable", $"{fieldName} {relative}: {ex.Message}");
        }

        try
        {
            var after = new FileInfo(full);
            after.Refresh();
            if (after.Length != declaredLength || after.LastWriteTimeUtc != declaredWriteTime)
            {
                throw new EvidenceFailure("artifact_changed", $"{fieldName} {relative} was modified during verification");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new EvidenceFailure("artifact_unreadable", $"{fieldName} {relative}: {ex.Message}");
        }

        if (expectedSha256 is not null && !string.Equals(expectedSha256, actualSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new EvidenceFailure(
                "artifact_hash_mismatch",
                $"{fieldName} {relative}: report declares {expectedSha256}, actual {actualSha256}");
        }

        return new ReuseArtifact(relative, readBytes, actualSha256);
    }

    private string Resolve(string reportedPath, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(reportedPath))
        {
            throw new EvidenceFailure("path_missing", $"{fieldName} path is empty");
        }

        if (reportedPath.Length > MaxPathLength)
        {
            throw new EvidenceFailure("path_too_long", $"{fieldName} path exceeds {MaxPathLength} characters");
        }

        if (reportedPath.IndexOf('\0') >= 0)
        {
            throw new EvidenceFailure("path_invalid", $"{fieldName} path contains a NUL character");
        }

        var colonProbe = reportedPath;
        if (colonProbe.Length >= 2 && char.IsLetter(colonProbe[0]) && colonProbe[1] == ':')
        {
            colonProbe = colonProbe[2..];
        }

        if (colonProbe.Contains(':'))
        {
            throw new EvidenceFailure("path_invalid", $"{fieldName} path contains a drive or alternate stream separator");
        }

        var segments = reportedPath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new EvidenceFailure("path_invalid", $"{fieldName} path has no segments");
        }

        foreach (var segment in segments)
        {
            if (segment == "..")
            {
                throw new EvidenceFailure("path_traversal", $"{fieldName} path contains '..': {reportedPath}");
            }
        }

        string full;
        try
        {
            full = Path.GetFullPath(Path.IsPathRooted(reportedPath) ? reportedPath : Path.Combine(_root, reportedPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new EvidenceFailure("path_invalid", $"{fieldName} path is not usable: {ex.Message}");
        }

        if (!IsInsideRoot(full))
        {
            throw new EvidenceFailure("path_outside_root", $"{fieldName} path escapes the artifact root: {reportedPath}");
        }

        var relative = Path.GetRelativePath(_root, full);
        if (relative == ".")
        {
            return full;
        }

        var current = _root;
        foreach (var part in relative.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (IsReparsePoint(current))
            {
                throw new EvidenceFailure("path_link_rejected", $"{fieldName} path crosses a link or junction: {reportedPath}");
            }
        }

        return full;
    }

    private bool IsInsideRoot(string full)
    {
        if (string.Equals(full, _root, _comparison))
        {
            return true;
        }

        return full.StartsWith(_rootWithSeparator, _comparison);
    }

    private string Relative(string full)
    {
        return Path.GetRelativePath(_root, full).Replace('\\', '/');
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }
}
