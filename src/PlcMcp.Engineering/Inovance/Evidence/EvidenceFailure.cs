namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Internal fail-closed signal raised while verifying upstream build evidence.
/// The message is always "code: detail" so callers/tests can assert on the stable code prefix.
/// </summary>
internal sealed class EvidenceFailure : Exception
{
    public EvidenceFailure(
        string code,
        string detail,
        IReadOnlyList<ReuseDiagnostic>? diagnostics = null,
        int? errorCount = null,
        IReadOnlyList<ReuseArtifact>? artifacts = null,
        bool completionObserved = false)
        : base($"{code}: {detail}")
    {
        Code = code;
        Detail = detail;
        Diagnostics = diagnostics ?? Array.Empty<ReuseDiagnostic>();
        ErrorCount = errorCount;
        Artifacts = artifacts ?? Array.Empty<ReuseArtifact>();
        CompletionObserved = completionObserved;
    }

    public string Code { get; }

    public string Detail { get; }

    public IReadOnlyList<ReuseDiagnostic> Diagnostics { get; }

    public int? ErrorCount { get; }

    public IReadOnlyList<ReuseArtifact> Artifacts { get; }

    public bool CompletionObserved { get; }
}
