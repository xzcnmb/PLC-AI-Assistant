using System.Text.Json;
using System.Text.Json.Serialization;
using PlcMcp.Engineering.Inovance;

namespace PlcMcp.Server.Governance;

/// <summary>Reads explicit, local configuration without changing the file or probing an IDE.</summary>
public static class InovanceReuseConfigurationFile
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static ReuseConfiguration Load(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("--inovance-reuse-config must be an absolute JSON file path.", nameof(path));
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 1024 * 1024)
            throw new ArgumentException("Reuse configuration must be an existing JSON file no larger than 1 MiB.", nameof(path));
        using var stream = file.OpenRead();
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Reuse configuration must be a JSON object.", nameof(path));
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (!names.Add(property.Name))
                throw new ArgumentException($"Duplicate reuse configuration field: {property.Name}.", nameof(path));
        }
        var configuration = document.RootElement.Deserialize<ReuseConfiguration>(Options)
            ?? throw new ArgumentException("Reuse configuration is empty.", nameof(path));
        Validate(configuration);
        return configuration;
    }

    public static void Validate(ReuseConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        configuration.WorkspaceRoot = Absolute(configuration.WorkspaceRoot, nameof(configuration.WorkspaceRoot), required: true);
        configuration.StateRoot = Absolute(configuration.StateRoot, nameof(configuration.StateRoot), required: true);
        if (Contains(configuration.WorkspaceRoot, configuration.StateRoot) || Contains(configuration.StateRoot, configuration.WorkspaceRoot))
            throw new ArgumentException("WorkspaceRoot and StateRoot must be separate, non-overlapping directories.");
        configuration.PythonExecutablePath = Absolute(configuration.PythonExecutablePath, nameof(configuration.PythonExecutablePath));
        configuration.AutoShopWorkerPath = Absolute(configuration.AutoShopWorkerPath, nameof(configuration.AutoShopWorkerPath));
        configuration.AutoShopProfilePath = Absolute(configuration.AutoShopProfilePath, nameof(configuration.AutoShopProfilePath));
        configuration.AutoShopInstallDirectory = Absolute(configuration.AutoShopInstallDirectory, nameof(configuration.AutoShopInstallDirectory));
        configuration.InoProShopExecutablePath = Absolute(configuration.InoProShopExecutablePath, nameof(configuration.InoProShopExecutablePath));
        configuration.InoProShopDriverPath = Absolute(configuration.InoProShopDriverPath, nameof(configuration.InoProShopDriverPath));
        if (configuration.TimeoutSeconds is < 1 or > 3600)
            throw new ArgumentException("TimeoutSeconds must be between 1 and 3600.");
        if (configuration.MaxOutputBytes is < 1024 or > 4 * 1024 * 1024)
            throw new ArgumentException("MaxOutputBytes must be between 1024 and 4194304.");

        bool autoShop = !string.IsNullOrEmpty(configuration.AutoShopWorkerPath);
        bool inoProShop = !string.IsNullOrEmpty(configuration.InoProShopExecutablePath);
        if (!autoShop && !inoProShop)
            throw new ArgumentException("Configure at least one AutoShopWorkerPath or InoProShopExecutablePath.");
        if (autoShop && (string.IsNullOrEmpty(configuration.PythonExecutablePath) ||
                         string.IsNullOrEmpty(configuration.AutoShopProfilePath) ||
                         string.IsNullOrEmpty(configuration.AutoShopInstallDirectory)))
            throw new ArgumentException("AutoShop requires PythonExecutablePath, AutoShopWorkerPath, AutoShopProfilePath and AutoShopInstallDirectory.");
        if (!autoShop && (!string.IsNullOrEmpty(configuration.AutoShopProfilePath) || !string.IsNullOrEmpty(configuration.AutoShopInstallDirectory)))
            throw new ArgumentException("AutoShop configuration is incomplete: AutoShopWorkerPath is required.");
        if (inoProShop)
        {
            if (string.IsNullOrEmpty(configuration.InoProShopDriverPath) ||
                string.IsNullOrWhiteSpace(configuration.InoProShopProfile) ||
                string.IsNullOrWhiteSpace(configuration.InoProShopVersion) ||
                configuration.InoProShopDriverSha256?.Length != 64 ||
                !configuration.InoProShopDriverSha256.All(Uri.IsHexDigit))
                throw new ArgumentException("InoProShop requires an executable, exact profile/version, driver path and 64-digit driver SHA-256.");
            if (configuration.InoProShopProfile.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
                configuration.InoProShopVersion.IndexOfAny(['\r', '\n', '\0']) >= 0)
                throw new ArgumentException("InoProShop profile/version contains invalid control characters.");
        }
        else if (!string.IsNullOrEmpty(configuration.InoProShopDriverPath) ||
                 !string.IsNullOrEmpty(configuration.InoProShopProfile) ||
                 !string.IsNullOrEmpty(configuration.InoProShopVersion) ||
                 !string.IsNullOrEmpty(configuration.InoProShopDriverSha256))
            throw new ArgumentException("InoProShop configuration is incomplete: InoProShopExecutablePath is required.");
    }

    private static string Absolute(string? value, string field, bool required = false)
    {
        if (string.IsNullOrWhiteSpace(value))
            return required ? throw new ArgumentException($"{field} is required.") : string.Empty;
        if (!Path.IsPathFullyQualified(value))
            throw new ArgumentException($"{field} must be an absolute path.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
    }

    private static bool Contains(string parent, string child)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(parent, child, comparison) ||
               child.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, comparison);
    }
}
