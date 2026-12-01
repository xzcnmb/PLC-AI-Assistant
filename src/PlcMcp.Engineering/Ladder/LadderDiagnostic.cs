using System.Text.Json.Serialization;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Ladder;

/// <summary>
/// A finding produced by any ladder pipeline stage (validator, generator, backend, simulator).
/// <see cref="Code"/> is a stable machine-readable code such as <c>LDR-001</c> (IR validation), <c>GEN-001</c> (generation),
/// <c>BD-&lt;VENDOR&gt;-001</c> (vendor backend; one segment per vendor), <c>SIM-001</c> (simulation).
/// </summary>
public sealed record LadderDiagnostic(
    [property: JsonPropertyName("severity")] DiagnosticSeverity Severity,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("networkId")] string? NetworkId = null,
    [property: JsonPropertyName("elementId")] string? ElementId = null,
    [property: JsonPropertyName("requirementId")] string? RequirementId = null);
