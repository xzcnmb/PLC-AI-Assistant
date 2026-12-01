using System;
using System.Collections.Generic;
using System.IO;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Raised when a caller-supplied path or argument violates the AutoShop reuse validation policy.
/// Derives from <see cref="UnauthorizedAccessException"/> so the backend's rejection handling is
/// uniform with the shared <see cref="ReuseWorkspace"/> refusals.
/// </summary>
internal sealed class AutoShopPathRejectedException : UnauthorizedAccessException
{
    public AutoShopPathRejectedException(string reason) : base(reason) { }
}

/// <summary>Raised when an AutoShop source project was found changed after a failed/cancelled run.</summary>
internal sealed class AutoShopSourceChangedException : IOException
{
    public AutoShopSourceChangedException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Thin, self-contained argument/path rules for the AutoShop adapter. All directory resolution,
/// containment, link rejection and directory snapshotting/verification is delegated to the shared
/// <see cref="ReuseWorkspace"/>; this type keeps only the AutoShop-specific roles:
/// within-project basename rules, fresh-destination/source separation (which the shared
/// <c>ResolveNewPath</c> does not check) and SHA-256 argument normalization. No snapshot logic is
/// duplicated here.
/// </summary>
internal static class AutoShopWorkspaceGuard
{
    /// <summary>Validate a within-project basename argument (no separators, traversal, drive or null bytes).</summary>
    public static void ValidateBasename(string value, string field)
    {
        if (value is null)
            throw new AutoShopPathRejectedException($"parameter '{field}' is missing");
        if (value.Length == 0 || value.IndexOf('\0') >= 0 || value.Contains('/') || value.Contains('\\') ||
            value == "." || value == ".." || value.Contains(':'))
        {
            throw new AutoShopPathRejectedException($"parameter '{field}' must be a project basename: {value}");
        }
    }

    /// <summary>
    /// Require a fresh destination to be separated from every resolved source directory (upstream
    /// refuses overlapping build/patch targets; the shared workspace only checks containment).
    /// </summary>
    public static void EnsureSeparatedFromSources(string destinationFull, IReadOnlyCollection<string> sourceFullPaths, string field)
    {
        foreach (var src in sourceFullPaths)
        {
            if (WorkspacePathRules.IsSameOrChild(src, destinationFull) ||
                WorkspacePathRules.IsSameOrChild(destinationFull, src))
            {
                throw new AutoShopPathRejectedException(
                    $"parameter '{field}' overlaps source directory '{src}'; fresh output must be separated");
            }
        }
    }

    /// <summary>Normalize/validate a SHA-256 hex argument (mirrors upstream <c>_norm_sha</c>).</summary>
    public static void ValidateSha256(string value, string field)
    {
        var text = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (text.Contains(':'))
            text = text.Substring(text.LastIndexOf(':') + 1);
        if (text.Length != 64)
            throw new AutoShopPathRejectedException($"parameter '{field}' is not a 64-character SHA-256: {value}");
        foreach (var c in text)
        {
            if (!Uri.IsHexDigit(c))
                throw new AutoShopPathRejectedException($"parameter '{field}' is not hexadecimal SHA-256: {value}");
        }
    }
}
