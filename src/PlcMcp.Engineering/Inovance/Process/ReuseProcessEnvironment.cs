using System.Text.RegularExpressions;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Environment policy for <see cref="ReuseProcessRunner"/>.
/// <para>
/// The child process never inherits the host environment: <see cref="ReuseProcessRunner"/> clears
/// <see cref="System.Diagnostics.ProcessStartInfo.Environment"/> and only the values produced here are
/// supplied. That keeps host secrets (tokens, proxy credentials, user profile layout) out of third-party
/// drivers while still providing the handful of OS variables that Windows and the Python standard library
/// actually need.
/// </para>
/// <para>
/// Caller-supplied variables are fail-closed: only names under the reserved <c>PLCMCP_</c> prefix or the
/// short list of locale/interpreter names below are accepted, and secret-shaped names are refused outright.
/// This is a name-based filter, not a secret scanner: it cannot prove that an accepted value is not
/// sensitive, so callers must still pass only non-secret coordination data.
/// </para>
/// </summary>
public static class ReuseProcessEnvironment
{
    /// <summary>Reserved prefix for host-to-driver coordination variables (for example <c>PLCMCP_INOPROSHOP_REQUEST</c>).</summary>
    public const string AllowedPrefix = "PLCMCP_";

    /// <summary>Maximum number of caller-supplied variables accepted in one request.</summary>
    public const int MaxVariableCount = 32;

    /// <summary>Maximum length of a single caller-supplied variable value.</summary>
    public const int MaxVariableValueLength = 8 * 1024;

    /// <summary>Maximum combined length of all caller-supplied variable names and values.</summary>
    public const int MaxTotalLength = 16 * 1024;

    private static readonly string[] MinimalVariableNames =
    {
        "SystemRoot",
        "SystemDrive",
        "windir",
        "TEMP",
        "TMP",
        "NUMBER_OF_PROCESSORS",
        "PROCESSOR_ARCHITECTURE",
        "PROCESSOR_IDENTIFIER",
        "OS"
    };

    private static readonly HashSet<string> AllowedCallerNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "LANG",
        "LC_ALL",
        "LC_CTYPE",
        "TZ",
        "PYTHONIOENCODING",
        "PYTHONUTF8",
        "PYTHONDONTWRITEBYTECODE"
    };

    private static readonly Regex SecretNamePattern = new(
        "(PASSWORD|PASSWD|PASSPHRASE|SECRET|TOKEN|API[_-]?KEY|ACCESS[_-]?KEY|CREDENTIAL|PRIVATE[_-]?KEY|CONNECTION[_-]?STRING)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex VariableNamePattern = new(
        "^[A-Za-z_][A-Za-z0-9_]{0,127}$",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Builds the complete child environment: a minimal OS baseline plus validated caller entries.
    /// Throws <see cref="ArgumentException"/> when a caller entry is not allowed.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Build(IReadOnlyDictionary<string, string>? requested)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (string name in MinimalVariableNames)
        {
            string? value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value))
            {
                resolved[name] = value;
            }
        }

        // Minimal PATH: system directories only, never the inherited user PATH.
        string systemRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? string.Empty;
        if (systemRoot.Length > 0)
        {
            resolved["PATH"] = Path.Combine(systemRoot, "System32") + Path.PathSeparator + systemRoot;
        }

        if (requested is null || requested.Count == 0)
        {
            return resolved;
        }

        if (requested.Count > MaxVariableCount)
        {
            throw new ArgumentException(
                $"Requested environment has {requested.Count} entries, which exceeds the {MaxVariableCount}-entry limit.",
                "environment");
        }

        int totalLength = 0;
        foreach (KeyValuePair<string, string> variable in requested)
        {
            ValidateName(variable.Key);
            ValidateValue(variable.Key, variable.Value);
            totalLength += variable.Key.Length + variable.Value.Length;
            resolved[variable.Key] = variable.Value;
        }

        if (totalLength > MaxTotalLength)
        {
            throw new ArgumentException(
                $"Requested environment is {totalLength} characters, which exceeds the {MaxTotalLength}-character limit.",
                "environment");
        }

        return resolved;
    }

    /// <summary>True when a caller-supplied variable name is explicitly allowed.</summary>
    public static bool IsAllowedName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !VariableNamePattern.IsMatch(name))
        {
            return false;
        }

        if (SecretNamePattern.IsMatch(name))
        {
            return false;
        }

        return name.StartsWith(AllowedPrefix, StringComparison.OrdinalIgnoreCase) ||
               AllowedCallerNames.Contains(name);
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Environment variable names cannot be null or empty.", "environment");
        }

        if (!VariableNamePattern.IsMatch(name))
        {
            throw new ArgumentException(
                $"Environment variable name '{name}' is not a valid identifier and is refused.",
                "environment");
        }

        if (SecretNamePattern.IsMatch(name))
        {
            throw new ArgumentException(
                $"Environment variable '{name}' looks like a secret and is refused: secrets must not be passed to external drivers.",
                "environment");
        }

        if (!name.StartsWith(AllowedPrefix, StringComparison.OrdinalIgnoreCase) && !AllowedCallerNames.Contains(name))
        {
            throw new ArgumentException(
                $"Environment variable '{name}' is not allowlisted. Only the '{AllowedPrefix}' prefix and a fixed locale/interpreter set are accepted.",
                "environment");
        }
    }

    private static void ValidateValue(string name, string? value)
    {
        if (value is null)
        {
            throw new ArgumentException($"Environment variable '{name}' has a null value.", "environment");
        }

        if (value.IndexOf('\0') >= 0)
        {
            throw new ArgumentException($"Environment variable '{name}' contains a NUL character.", "environment");
        }

        if (value.Length > MaxVariableValueLength)
        {
            throw new ArgumentException(
                $"Environment variable '{name}' is {value.Length} characters, which exceeds the {MaxVariableValueLength}-character limit.",
                "environment");
        }

        if (value.Contains("-----BEGIN", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Environment variable '{name}' contains an embedded key block and is refused.",
                "environment");
        }
    }
}
