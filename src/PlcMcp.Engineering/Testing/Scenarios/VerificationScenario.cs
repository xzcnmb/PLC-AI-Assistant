using System.Text.Json.Serialization;

namespace PlcMcp.Engineering.Testing.Scenarios;

/// <summary>
/// Boolean comparison used by a <see cref="ScenarioAssertion"/>. The Level 1 slice is
/// Boolean-only, so <see cref="Expected"/> is always a <see cref="bool"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ScenarioAssertionOperator
{
    Equals,
    NotEquals
}

/// <summary>
/// A timed input update. The values are committed to the variable image at the first scan
/// boundary <c>t</c> where <c>t &gt;= AtMs</c>, never mid-scan. When several steps target the
/// same variable, scenario list order breaks the tie: the earliest pending step whose
/// <see cref="AtMs"/> has been reached is applied first, so a later step on the same variable
/// overrides it at its own boundary.
/// </summary>
public sealed class ScenarioStep
{
    /// <summary>Millisecond offset from simulation start; must be non-negative.</summary>
    [JsonPropertyName("atMs")] public int AtMs { get; init; }

    /// <summary>Boolean values committed to the image before the scan at this boundary.</summary>
    [JsonPropertyName("setInputs")] public IReadOnlyDictionary<string, bool> SetInputs { get; init; } = new Dictionary<string, bool>();

    [JsonPropertyName("comment")] public string? Comment { get; init; }
}

/// <summary>
/// An expectation checked against the post-scan variable image at the first scan boundary
/// <c>t</c> where <c>t &gt;= AtMs</c>. A failed assertion is reported in
/// <c>AssertionResults</c> with the observed value; it does not abort the scan loop.
/// </summary>
public sealed class ScenarioAssertion
{
    /// <summary>Millisecond offset from simulation start; must be non-negative.</summary>
    [JsonPropertyName("atMs")] public int AtMs { get; init; }

    /// <summary>Variable symbol compared by the assertion; must be resolvable in the program or scenario.</summary>
    [JsonPropertyName("variable")] public string Variable { get; init; } = string.Empty;

    [JsonPropertyName("operator")] public ScenarioAssertionOperator Operator { get; init; } = ScenarioAssertionOperator.Equals;

    [JsonPropertyName("expected")] public bool Expected { get; init; }

    [JsonPropertyName("comment")] public string? Comment { get; init; }
}

/// <summary>
/// Vendor-neutral Level 1 verification scenario (架构方案 §6.4). A scenario drives one
/// deterministic replay of a <c>LadderProgram</c>: <see cref="InitialValues"/> seeds the
/// Boolean variable image before scan 0, <see cref="Steps"/> commit timed input updates at
/// scan boundaries, and <see cref="Assertions"/> check post-scan values at their boundaries.
/// Serialized with <c>EngineeringJson.Options</c> (camelCase, string enums).
/// </summary>
public sealed class VerificationScenario
{
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; init; } = "1.0";

    [JsonPropertyName("scenarioId")] public string ScenarioId { get; init; } = string.Empty;

    [JsonPropertyName("title")] public string? Title { get; init; }

    /// <summary>Scan period in milliseconds. Must be positive. Default 10 ms.</summary>
    [JsonPropertyName("cycleMs")] public int CycleMs { get; init; } = 10;

    /// <summary>
    /// Optional explicit horizon. The simulated horizon is the maximum of every step time,
    /// every assertion time, and this value.
    /// </summary>
    [JsonPropertyName("durationMs")] public int? DurationMs { get; init; }

    /// <summary>
    /// Optional trace sampling period. Defaults to <see cref="CycleMs"/>, which samples the
    /// whole image after every scan.
    /// </summary>
    [JsonPropertyName("traceEveryMs")] public int? TraceEveryMs { get; init; }

    [JsonPropertyName("initialValues")] public IReadOnlyDictionary<string, bool> InitialValues { get; init; } = new Dictionary<string, bool>();

    [JsonPropertyName("steps")] public IReadOnlyList<ScenarioStep> Steps { get; init; } = Array.Empty<ScenarioStep>();

    [JsonPropertyName("assertions")] public IReadOnlyList<ScenarioAssertion> Assertions { get; init; } = Array.Empty<ScenarioAssertion>();

    /// <summary>Optional per-scenario override of <see cref="Simulation.SimulationLimits.MaxScans"/>.</summary>
    [JsonPropertyName("maxScans")] public int? MaxScans { get; init; }

    /// <summary>Optional per-scenario override of <see cref="Simulation.SimulationLimits.MaxTraceSamples"/>.</summary>
    [JsonPropertyName("maxTraceSamples")] public int? MaxTraceSamples { get; init; }

    /// <summary>Optional per-scenario override of <see cref="Simulation.SimulationLimits.MaxScenarioEvents"/>.</summary>
    [JsonPropertyName("maxScenarioEvents")] public int? MaxScenarioEvents { get; init; }
}
