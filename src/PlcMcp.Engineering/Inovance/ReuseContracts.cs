using System.Text.Json;

namespace PlcMcp.Engineering.Inovance;

/// <summary>Explicit, local-only reuse configuration. Enabling it does not qualify an IDE or CPU.</summary>
public sealed class ReuseConfiguration
{
    public string WorkspaceRoot { get; set; } = string.Empty;
    public string StateRoot { get; set; } = string.Empty;
    public string PythonExecutablePath { get; set; } = string.Empty;
    public string AutoShopWorkerPath { get; set; } = string.Empty;
    public string AutoShopProfilePath { get; set; } = string.Empty;
    public string AutoShopInstallDirectory { get; set; } = string.Empty;
    public string InoProShopExecutablePath { get; set; } = string.Empty;
    public string InoProShopProfile { get; set; } = string.Empty;
    public string InoProShopVersion { get; set; } = string.Empty;
    public string InoProShopDriverPath { get; set; } = string.Empty;
    public string InoProShopDriverSha256 { get; set; } = string.Empty;
    public bool EnableOfflineBuild { get; set; }
    public int TimeoutSeconds { get; set; } = 120;
    public int MaxOutputBytes { get; set; } = 4 * 1024 * 1024;
}

public sealed record ReuseResult(
    bool Success,
    string Code,
    string Message,
    JsonElement? Data = null,
    bool OutcomeUnknown = false,
    bool NativeCompiled = false);

public interface IReuseBackend
{
    string Id { get; }
    Task<ReuseResult> DoctorAsync(CancellationToken cancellationToken = default);
    Task<ReuseResult> ExecuteAsync(string operation, JsonElement arguments, CancellationToken cancellationToken = default);
}

public sealed record ReuseProcessRequest(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string? StandardInput,
    IReadOnlyDictionary<string, string>? Environment,
    TimeSpan Timeout,
    int MaxOutputBytes);

public sealed record ReuseProcessResult(
    int? ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut = false,
    bool OutputLimitExceeded = false);

public interface IReuseProcessRunner
{
    Task<ReuseProcessResult> RunAsync(ReuseProcessRequest request, CancellationToken cancellationToken = default);
}

public sealed record ReuseFileEntry(string RelativePath, long Length, string Sha256);
public sealed record ReuseDirectorySnapshot(string Root, IReadOnlyList<ReuseFileEntry> Files, string Sha256);
public sealed record ReuseDiagnostic(string Severity, string Message, string? File = null, int? Line = null, string? Block = null, string? RawDiagnostic = null);
public sealed record ReuseArtifact(string RelativePath, long Length, string Sha256);
public sealed record ReuseBuildEvidence(bool Success, bool CompletionObserved, int? ErrorCount,
    IReadOnlyList<ReuseDiagnostic> Diagnostics, IReadOnlyList<ReuseArtifact> Artifacts, string Message);

public sealed record ReuseJobInfo(string JobId, string Backend, string Operation, string State,
    DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt = null, ReuseResult? Result = null);
