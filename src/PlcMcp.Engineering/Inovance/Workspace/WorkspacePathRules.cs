namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Shared path/cleanup rules for the Inovance reuse workspace. Windows-style comparison is used
/// because the reuse backends only run on Windows IDE installations.
/// </summary>
internal static class WorkspacePathRules
{
    internal static readonly StringComparison Comparison = StringComparison.OrdinalIgnoreCase;

    internal static string WithTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;

    /// <summary>True when <paramref name="candidate"/> is <paramref name="parent"/> itself or lies below it.</summary>
    internal static bool IsSameOrChild(string parent, string candidate)
    {
        if (string.Equals(parent, candidate, Comparison))
        {
            return true;
        }

        return candidate.StartsWith(WithTrailingSeparator(parent), Comparison);
    }

    /// <summary>Converts a platform relative path to the stable forward-slash form used in snapshots and manifests.</summary>
    internal static string ToPosixRelative(string relative) => relative.Replace('\\', '/');

    /// <summary>Converts a snapshot/manifest relative path back to a platform path.</summary>
    internal static string ToPlatformRelative(string relative) => relative.Replace('/', Path.DirectorySeparatorChar);

    /// <summary>Rejects absolute, drive-qualified, alternate-data-stream and parent-relative archive entry names.</summary>
    internal static bool IsSafeArchiveEntryName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (name.Contains('\\') || name.Contains(':') || name.StartsWith('/') || Path.IsPathRooted(name))
        {
            return false;
        }

        foreach (var segment in name.Split('/'))
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Best-effort removal of a partially written working copy; never throws.</summary>
    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            foreach (var entry in Directory.GetFileSystemEntries(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best effort only.
                }
            }

            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover directory is reported by the caller; cleanup must not mask the original failure.
        }
    }

    /// <summary>Best-effort removal of a partially written archive; never throws.</summary>
    internal static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort only.
        }
    }
}
