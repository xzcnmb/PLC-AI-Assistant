using System.Text.Json.Serialization;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Testing.Scenarios;

namespace PlcMcp.Engineering.Testing.Simulation;

/// <summary>
/// Hard budgets that keep a Level 1 replay bounded. Exceeding one is reported as an error
/// diagnostic (<c>E_SIM_SCAN_BUDGET</c>, <c>E_SIM_TRACE_BUDGET</c>, <c>E_SIM_EVENT_BUDGET</c>,
/// <c>E_SIM_NODE_BUDGET</c>, <c>E_SIM_EVALUATION_BUDGET</c>, <c>E_SIM_WORK_BUDGET</c>,
/// <c>E_SIM_TRACE_VALUE_BUDGET</c>)
/// before any scan runs; the simulator never truncates silently. These are resource limits
/// of the offline simulation product, not limits or guarantees of a native PLC runtime.
/// A scenario may lower the scan/trace/event budgets, not raise them above these defaults.
/// </summary>
public static class SimulationLimits
{
    public const int DefaultMaxScans = 100_000;
    public const int DefaultMaxTraceSamples = 20_000;
    public const int DefaultMaxScenarioEvents = 10_000;
    public const int MaxNodes = 20_000;
    /// <summary>Total input nodes across every network, checked before graph compilation.</summary>
    public const int MaxTotalNodes = 20_000;
    /// <summary>Maximum compiled node evaluations across all planned scans.</summary>
    public const long MaxNodeScanEvaluations = 10_000_000;
    /// <summary>Maximum scans times input nodes, connections, steps and assertions combined.</summary>
    public const long MaxScanWorkEvaluations = 20_000_000;
    /// <summary>Maximum Boolean image entries retained across all trace samples.</summary>
    public const long MaxTraceStoredValues = 1_000_000;
}

/// <summary>One post-scan image snapshot at a sampling boundary. Keys follow a fixed case-insensitive canonical order.</summary>
public sealed record TraceSample(
    [property: JsonPropertyName("timeMs")] int TimeMs,
    [property: JsonPropertyName("scan")] int Scan,
    [property: JsonPropertyName("values")] IReadOnlyDictionary<string, bool> Values);

/// <summary>Outcome of one <see cref="ScenarioAssertion"/> evaluated against the post-scan image.</summary>
public sealed record AssertionOutcome(
    [property: JsonPropertyName("atMs")] int AtMs,
    [property: JsonPropertyName("variable")] string Variable,
    [property: JsonPropertyName("operator")] ScenarioAssertionOperator Operator,
    [property: JsonPropertyName("expected")] bool Expected,
    [property: JsonPropertyName("evaluatedAtMs")] int EvaluatedAtMs,
    [property: JsonPropertyName("evaluatedAfterScan")] int EvaluatedAfterScan,
    [property: JsonPropertyName("actual")] bool Actual,
    [property: JsonPropertyName("passed")] bool Passed);

/// <summary>
/// Result of a deterministic Level 1 replay. <see cref="Run"/> is a pure function of
/// (program, scenario, variables): replaying with the same inputs produces identical
/// <see cref="Trace"/>, <see cref="AssertionResults"/>, and SHA-256 evidence hashes.
/// Level 1 results approximate Boolean rung logic only and must not be described as full
/// behavioral equivalence with a vendor CPU.
/// </summary>
public sealed class SimulationResult
{
    /// <summary>True when no error diagnostic was produced and every assertion passed.</summary>
    [JsonPropertyName("passed")] public bool Passed { get; init; }

    [JsonPropertyName("scenarioId")] public string ScenarioId { get; init; } = string.Empty;
    [JsonPropertyName("programId")] public string ProgramId { get; init; } = string.Empty;

    /// <summary>Scan count actually executed; 0 when validation rejected the run.</summary>
    [JsonPropertyName("scanCount")] public int ScanCount { get; init; }

    [JsonPropertyName("cycleMs")] public int CycleMs { get; init; }
    [JsonPropertyName("horizonMs")] public int HorizonMs { get; init; }

    [JsonPropertyName("trace")] public IReadOnlyList<TraceSample> Trace { get; init; } = Array.Empty<TraceSample>();
    [JsonPropertyName("assertionResults")] public IReadOnlyList<AssertionOutcome> AssertionResults { get; init; } = Array.Empty<AssertionOutcome>();
    [JsonPropertyName("finalValues")] public IReadOnlyDictionary<string, bool> FinalValues { get; init; } = new Dictionary<string, bool>();
    [JsonPropertyName("diagnostics")] public IReadOnlyList<EngineeringDiagnostic> Diagnostics { get; init; } = Array.Empty<EngineeringDiagnostic>();

    /// <summary>Lowercase hex SHA-256 of the canonical camelCase JSON of the program IR.</summary>
    [JsonPropertyName("programHash")] public string? ProgramHash { get; init; }

    /// <summary>Lowercase hex SHA-256 of the canonical camelCase JSON of the scenario.</summary>
    [JsonPropertyName("scenarioHash")] public string? ScenarioHash { get; init; }

    /// <summary>Lowercase hex SHA-256 of the canonical trace text (time, scan, lowercase symbol=value rows).</summary>
    [JsonPropertyName("traceHash")] public string? TraceHash { get; init; }

    public static SimulationResult Failed(
        string scenarioId,
        string programId,
        IReadOnlyList<EngineeringDiagnostic> diagnostics) => new()
        {
            Passed = false,
            ScenarioId = scenarioId,
            ProgramId = programId,
            Diagnostics = diagnostics.ToArray()
        };
}
