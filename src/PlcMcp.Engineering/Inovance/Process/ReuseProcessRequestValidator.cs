namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Normalized, validated form of a <see cref="ReuseProcessRequest"/>. Produced only by
/// <see cref="ReuseProcessRequestValidator.Validate"/> so that the runner never has to re-check caller input.
/// </summary>
public sealed record ReuseProcessPlan(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string? StandardInput,
    IReadOnlyDictionary<string, string> Environment,
    TimeSpan Timeout,
    int MaxOutputBytes);

/// <summary>
/// Fail-closed validation for external process requests.
/// <para>
/// Rules: the executable must be an absolute existing file, the working directory must be an absolute existing
/// directory that is not a reparse point (junction/symlink, which would silently redirect the working directory
/// outside the caller's intent), arguments are passed as an argument list only, the timeout and output cap must be
/// finite and inside fixed bounds, and the environment is rebuilt by <see cref="ReuseProcessEnvironment"/>.
/// </para>
/// </summary>
public static class ReuseProcessRequestValidator
{
    /// <summary>Maximum number of arguments accepted in one request.</summary>
    public const int MaxArgumentCount = 256;

    /// <summary>Maximum length of a single argument.</summary>
    public const int MaxArgumentLength = 32 * 1024;

    /// <summary>Maximum combined length of all arguments.</summary>
    public const int MaxTotalArgumentLength = 256 * 1024;

    /// <summary>Maximum UTF-16 length of the optional standard input payload.</summary>
    public const int MaxStandardInputLength = 4 * 1024 * 1024;

    /// <summary>Maximum accepted timeout. Longer runs must be split into separate, observable jobs.</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromHours(1);

    /// <summary>Maximum accepted stdout+stderr cap.</summary>
    public const int MaxOutputBytesLimit = 64 * 1024 * 1024;

    /// <summary>Validates a request and returns its normalized plan. Throws <see cref="ArgumentException"/> on any violation.</summary>
    public static ReuseProcessPlan Validate(ReuseProcessRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        string executablePath = RequireAbsoluteFile(request.ExecutablePath, nameof(request.ExecutablePath));
        string workingDirectory = RequireAbsoluteDirectory(request.WorkingDirectory, nameof(request.WorkingDirectory));
        IReadOnlyList<string> arguments = ValidateArguments(request.Arguments);
        TimeSpan timeout = ValidateTimeout(request.Timeout);
        int maxOutputBytes = ValidateMaxOutputBytes(request.MaxOutputBytes);

        if (request.StandardInput is { Length: > MaxStandardInputLength } standardInput)
        {
            throw new ArgumentException(
                $"StandardInput is {standardInput.Length} characters, which exceeds the {MaxStandardInputLength}-character limit.",
                nameof(request.StandardInput));
        }

        IReadOnlyDictionary<string, string> environment = ReuseProcessEnvironment.Build(request.Environment);

        return new ReuseProcessPlan(
            executablePath,
            arguments,
            workingDirectory,
            request.StandardInput,
            environment,
            timeout,
            maxOutputBytes);
    }

    /// <summary>Requires a non-empty absolute path that resolves to an existing file.</summary>
    public static string RequireAbsoluteFile(string? path, string parameterName)
    {
        string fullPath = RequireAbsolutePath(path, parameterName);

        if (Directory.Exists(fullPath))
        {
            throw new ArgumentException($"{parameterName} '{fullPath}' is a directory, not an executable file.", parameterName);
        }

        if (!File.Exists(fullPath))
        {
            throw new ArgumentException($"{parameterName} '{fullPath}' does not exist.", parameterName);
        }

        return fullPath;
    }

    /// <summary>Requires a non-empty absolute path that resolves to an existing directory which is not a reparse point.</summary>
    public static string RequireAbsoluteDirectory(string? path, string parameterName)
    {
        string fullPath = RequireAbsolutePath(path, parameterName);

        if (!Directory.Exists(fullPath))
        {
            throw new ArgumentException($"{parameterName} '{fullPath}' does not exist or is not a directory.", parameterName);
        }

        if (IsReparsePoint(fullPath))
        {
            throw new ArgumentException(
                $"{parameterName} '{fullPath}' is a reparse point (junction or symbolic link), which is refused.",
                parameterName);
        }

        return fullPath;
    }

    /// <summary>True when the path carries <see cref="FileAttributes.ReparsePoint"/>. Never throws.</summary>
    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Requires a non-empty absolute path without control characters and normalizes it.</summary>
    public static string RequireAbsolutePath(string? path, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException($"{parameterName} must be a non-empty absolute path.", parameterName);
        }

        foreach (char c in path)
        {
            if (char.IsControl(c))
            {
                throw new ArgumentException(
                    $"{parameterName} contains a control character (U+{(int)c:X4}) and is refused.",
                    parameterName);
            }
        }

        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException($"{parameterName} '{path}' must be an absolute path.", parameterName);
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            throw new ArgumentException($"{parameterName} '{path}' is not a valid path: {ex.Message}", parameterName);
        }

        return fullPath;
    }

    private static IReadOnlyList<string> ValidateArguments(IReadOnlyList<string>? arguments)
    {
        if (arguments is null)
        {
            throw new ArgumentException("Arguments cannot be null; pass an empty list for no arguments.", "arguments");
        }

        if (arguments.Count > MaxArgumentCount)
        {
            throw new ArgumentException(
                $"Arguments contains {arguments.Count} entries, which exceeds the {MaxArgumentCount}-entry limit.",
                "arguments");
        }

        var validated = new List<string>(arguments.Count);
        long totalLength = 0;

        foreach (string? argument in arguments)
        {
            if (argument is null)
            {
                throw new ArgumentException("Arguments cannot contain null entries.", "arguments");
            }

            if (argument.IndexOf('\0') >= 0)
            {
                throw new ArgumentException("Arguments cannot contain a NUL character (U+0000).", "arguments");
            }

            if (argument.Length > MaxArgumentLength)
            {
                throw new ArgumentException(
                    $"An argument is {argument.Length} characters, which exceeds the {MaxArgumentLength}-character limit.",
                    "arguments");
            }

            totalLength += argument.Length;
            validated.Add(argument);
        }

        if (totalLength > MaxTotalArgumentLength)
        {
            throw new ArgumentException(
                $"Arguments total {totalLength} characters, which exceeds the {MaxTotalArgumentLength}-character limit.",
                "arguments");
        }

        return validated;
    }

    private static TimeSpan ValidateTimeout(TimeSpan timeout)
    {
        if (timeout == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Timeout must be finite; infinite waits are refused.");
        }

        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Timeout must be greater than zero.");
        }

        if (timeout > MaxTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                timeout,
                $"Timeout must not exceed {MaxTimeout}.");
        }

        return timeout;
    }

    private static int ValidateMaxOutputBytes(int maxOutputBytes)
    {
        if (maxOutputBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutputBytes), maxOutputBytes, "MaxOutputBytes must be greater than zero.");
        }

        if (maxOutputBytes > MaxOutputBytesLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxOutputBytes),
                maxOutputBytes,
                $"MaxOutputBytes must not exceed {MaxOutputBytesLimit}.");
        }

        return maxOutputBytes;
    }
}
