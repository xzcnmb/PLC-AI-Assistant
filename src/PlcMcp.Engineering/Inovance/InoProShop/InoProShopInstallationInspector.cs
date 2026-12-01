using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Read-only InoProShop installation inspection seam. Implementations must never start the IDE, the
/// driver or a device: they only read file metadata and hashes.
/// </summary>
public interface IInoProShopInstallationInspector
{
    Task<ReuseResult> InspectAsync(ReuseConfiguration configuration, CancellationToken cancellationToken = default);
}

/// <summary>
/// Default self-contained doctor for the InoProShop backend. It statically locks, before any IDE run:
/// <list type="bullet">
/// <item>an absolute, existing InoProShop executable path,</item>
/// <item>the exact executable version pin (<see cref="ReuseConfiguration.InoProShopVersion"/>),</item>
/// <item>the exact <c>--profile</c> value,</item>
/// <item>the absolute driver path and its exact SHA-256 (<see cref="ReuseConfiguration.InoProShopDriverSha256"/>),</item>
/// <item>a bounded workspace root and a non-conflicting state root.</item>
/// </list>
/// Any missing or mismatched item returns <c>Success=false</c> with an explicit code and
/// <c>data.capability = "Unsupported"</c>. A fully satisfied doctor reports <c>"Experimental"</c>: a local
/// installation match is not proof of a working IDE automation on this host, and this backend has never
/// been executed against a real InoProShop installation.
/// <para>
/// The shared <c>AutoShopRuntimeDoctor</c>-style shared doctor (Inovance/Doctor) and the shared
/// <c>ReuseWorkspace</c> are still owned by other agents; this type is the local, contract-shaped
/// equivalent for the InoProShop backend and can be swapped for the shared implementation at integration.
/// </para>
/// </summary>
public sealed class LocalInoProShopInstallationInspector : IInoProShopInstallationInspector
{
    private readonly Func<string, string?> _readExecutableVersion;

    /// <param name="readExecutableVersion">
    /// Test seam. Production passes <c>null</c> and reads <see cref="FileVersionInfo"/>; the override only
    /// affects the reported version string, never the file existence / hash checks.
    /// </param>
    public LocalInoProShopInstallationInspector(Func<string, string?>? readExecutableVersion = null)
    {
        _readExecutableVersion = readExecutableVersion ?? DefaultReadExecutableVersion;
    }

    public Task<ReuseResult> InspectAsync(ReuseConfiguration configuration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        cancellationToken.ThrowIfCancellationRequested();

        var checks = new List<InoProShopCheck>();

        // ---- executable -------------------------------------------------------------------
        string exePath = configuration.InoProShopExecutablePath?.Trim() ?? string.Empty;
        bool exeConfigured = exePath.Length > 0;
        bool exeAbsolute = exeConfigured && SafeIsFullyQualified(exePath);
        bool exeExists = exeAbsolute && SafeFileExists(exePath);
        checks.Add(new("executable_configured", exeConfigured,
            exeConfigured ? exePath : "InoProShopExecutablePath is not configured."));
        checks.Add(new("executable_absolute", exeAbsolute,
            exeAbsolute ? "Executable path is absolute." : "Executable path must be an absolute path."));
        checks.Add(new("executable_exists", exeExists,
            exeExists ? "Executable exists." : "Configured InoProShop executable does not exist."));

        // ---- exact version pin -------------------------------------------------------------
        string expectedVersion = configuration.InoProShopVersion?.Trim() ?? string.Empty;
        bool versionPinned = expectedVersion.Length > 0;
        string? actualVersion = exeExists ? _readExecutableVersion(exePath) : null;
        bool versionMatch = versionPinned && actualVersion is not null &&
                            string.Equals(actualVersion.Trim(), expectedVersion, StringComparison.OrdinalIgnoreCase);
        checks.Add(new("version_pinned", versionPinned,
            versionPinned ? $"Version pin '{expectedVersion}'." : "InoProShopVersion is required; an unpinned IDE version is not supported."));
        checks.Add(new("version_match", versionMatch, versionMatch
            ? $"Exact executable version '{actualVersion}' matches the pin."
            : $"Expected exact version '{expectedVersion}', actual '{actualVersion ?? "<unreadable>"}'."));

        // ---- profile ----------------------------------------------------------------------
        string profile = configuration.InoProShopProfile?.Trim() ?? string.Empty;
        bool profileConfigured = profile.Length > 0;
        bool profileSane = profileConfigured && IsSingleLineArgument(profile);
        checks.Add(new("profile_configured", profileConfigured,
            profileConfigured ? $"Profile '{profile}'." : "InoProShopProfile is required."));
        checks.Add(new("profile_sane", profileSane,
            profileSane ? "Profile is a single-line value." : "Profile must not contain quotes, line breaks or null bytes."));

        // ---- driver path + SHA-256 --------------------------------------------------------
        string driverPath = configuration.InoProShopDriverPath?.Trim() ?? string.Empty;
        bool driverConfigured = driverPath.Length > 0;
        bool driverAbsolute = driverConfigured && SafeIsFullyQualified(driverPath);
        bool driverExists = driverAbsolute && SafeFileExists(driverPath);
        bool driverSane = driverConfigured && IsSingleLineArgument(driverPath);
        string expectedSha = (configuration.InoProShopDriverSha256 ?? string.Empty).Trim().ToLowerInvariant();
        bool shaPinned = IsSha256(expectedSha);
        string? actualSha = null;
        if (driverExists)
        {
            try
            {
                actualSha = Sha256File(driverPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                actualSha = null;
            }
        }

        bool shaMatch = shaPinned && actualSha is not null &&
                        string.Equals(actualSha, expectedSha, StringComparison.Ordinal);
        checks.Add(new("driver_configured", driverConfigured,
            driverConfigured ? driverPath : "InoProShopDriverPath is not configured."));
        checks.Add(new("driver_absolute", driverAbsolute,
            driverAbsolute ? "Driver path is absolute." : "Driver path must be an absolute path."));
        checks.Add(new("driver_exists", driverExists,
            driverExists ? "Driver exists." : "Configured offline driver does not exist."));
        checks.Add(new("driver_sane", driverSane,
            driverSane ? "Driver path is a single-line value." : "Driver path must not contain quotes, line breaks or null bytes."));
        checks.Add(new("driver_sha256_pinned", shaPinned,
            shaPinned ? $"Driver SHA-256 pin '{expectedSha}'." : "InoProShopDriverSha256 must be a 64-character hex pin."));
        checks.Add(new("driver_sha256_match", shaMatch, shaMatch
            ? $"Driver SHA-256 verified: {actualSha}."
            : $"Driver SHA-256 mismatch: expected '{expectedSha}', actual '{actualSha ?? "<unreadable>"}'."));

        // ---- workspace / state root -------------------------------------------------------
        string workspaceRoot = configuration.WorkspaceRoot?.Trim() ?? string.Empty;
        bool workspaceOk = false;
        string workspaceDetail = "WorkspaceRoot is not configured.";
        if (workspaceRoot.Length > 0)
        {
            try
            {
                var full = Path.GetFullPath(workspaceRoot);
                var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var driveRoot = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!Path.IsPathFullyQualified(workspaceRoot))
                    workspaceDetail = "WorkspaceRoot must be an absolute path.";
                else if (!Directory.Exists(full))
                    workspaceDetail = "WorkspaceRoot does not exist: " + full;
                else if (IsReparsePoint(full))
                    workspaceDetail = "WorkspaceRoot is a reparse point.";
                else if (driveRoot is not null && string.Equals(trimmed, driveRoot, StringComparison.OrdinalIgnoreCase))
                    workspaceDetail = "WorkspaceRoot must not be a drive root.";
                else
                {
                    workspaceOk = true;
                    workspaceDetail = "WorkspaceRoot is bounded: " + full;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                workspaceDetail = "WorkspaceRoot is not a valid path: " + ex.Message;
            }
        }
        checks.Add(new("workspace_root", workspaceOk, workspaceDetail));

        bool stateRootOk = true;
        string stateDetail = "StateRoot is not configured (nothing to exclude from working copies).";
        if (!string.IsNullOrWhiteSpace(configuration.StateRoot))
        {
            try
            {
                var stateFull = Path.GetFullPath(configuration.StateRoot).TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var wsFull = workspaceRoot.Length == 0
                    ? string.Empty
                    : Path.GetFullPath(workspaceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                stateRootOk = !string.Equals(stateFull, wsFull, PathComparison);
                stateDetail = stateRootOk
                    ? "StateRoot is distinct from WorkspaceRoot."
                    : "StateRoot must not be the WorkspaceRoot itself.";
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                stateRootOk = false;
                stateDetail = "StateRoot is not a valid path: " + ex.Message;
            }
        }
        checks.Add(new("state_root", stateRootOk, stateDetail));

        // ---- compose ----------------------------------------------------------------------
        var failing = checks.FirstOrDefault(c => !c.Passed);
        bool healthy = failing is null;
        string code = healthy ? "ok" : FailureCode(failing!.Name);

        var payload = new JsonObject
        {
            ["backend"] = InoProShopReuseBackend.BackendId,
            ["capability"] = healthy ? "Experimental" : "Unsupported",
            ["executablePath"] = exePath,
            ["expectedVersion"] = expectedVersion,
            ["actualVersion"] = actualVersion,
            ["profile"] = profile,
            ["driverPath"] = driverPath,
            ["expectedDriverSha256"] = expectedSha,
            ["actualDriverSha256"] = actualSha,
            ["workspaceRoot"] = workspaceRoot,
            ["stateRoot"] = configuration.StateRoot ?? string.Empty,
            ["enableOfflineBuild"] = configuration.EnableOfflineBuild,
            ["ideLaunched"] = false,
            ["checks"] = new JsonArray(checks.Select(c => (JsonNode)new JsonObject
            {
                ["name"] = c.Name,
                ["passed"] = c.Passed,
                ["detail"] = c.Detail,
            }).ToArray()),
        };

        var data = JsonSerializer.SerializeToElement(payload);
        var message = healthy
            ? $"InoProShop local configuration matches the pin (version '{actualVersion}', driver SHA-256 '{actualSha}', profile '{profile}'). " +
              "IDE automation itself is unverified on this host (Experimental)."
            : "InoProShop Unsupported: " + string.Join("; ", checks.Where(c => !c.Passed).Select(c => c.Name + ": " + c.Detail));

        return Task.FromResult(new ReuseResult(healthy, code, message, data));
    }

    /// <summary>Explicit, stable code per failed doctor check (never a generic "failed").</summary>
    private static string FailureCode(string checkName) => checkName switch
    {
        "executable_configured" => "inoproshop_executable_not_configured",
        "executable_absolute" => "inoproshop_executable_not_absolute",
        "executable_exists" => "inoproshop_executable_missing",
        "version_pinned" => "inoproshop_version_not_pinned",
        "version_match" => "inoproshop_version_mismatch",
        "profile_configured" => "inoproshop_profile_not_configured",
        "profile_sane" => "inoproshop_profile_invalid",
        "driver_configured" => "inoproshop_driver_not_configured",
        "driver_absolute" => "inoproshop_driver_not_absolute",
        "driver_exists" => "inoproshop_driver_missing",
        "driver_sane" => "inoproshop_driver_path_invalid",
        "driver_sha256_pinned" => "inoproshop_driver_sha256_not_pinned",
        "driver_sha256_match" => "inoproshop_driver_sha256_mismatch",
        "workspace_root" => "inoproshop_workspace_root_invalid",
        "state_root" => "inoproshop_state_root_conflict",
        _ => "inoproshop_not_ready",
    };

    private sealed record InoProShopCheck(string Name, bool Passed, string Detail);

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string? DefaultReadExecutableVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return info.FileVersion ?? info.ProductVersion;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static bool SafeIsFullyQualified(string path)
    {
        try
        {
            return Path.IsPathFullyQualified(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool SafeFileExists(string path)
    {
        try
        {
            return File.Exists(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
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

    private static bool IsSingleLineArgument(string value) =>
        value.IndexOf('\0') < 0 && value.IndexOf('\r') < 0 && value.IndexOf('\n') < 0 && value.IndexOf('"') < 0;

    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
