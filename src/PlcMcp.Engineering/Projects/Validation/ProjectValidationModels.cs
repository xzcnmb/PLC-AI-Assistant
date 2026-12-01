using System.Text.Json.Serialization;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Projects.Validation;

/// <summary>
/// Stable diagnostic codes emitted by <see cref="EngineeringProjectValidator"/> (<c>PRJ-*</c>) and
/// <see cref="RequirementGate"/> (<c>REQ-*</c>). Codes are part of the tool contract: never renumber,
/// only append. All rules are pure static analysis of an <see cref="EngineeringProject"/>; no device,
/// simulator or vendor IDE is contacted.
/// <para>
/// PRJ (project graph consistency):
/// <list type="table">
/// <item><term>PRJ-001 Error</term><description>variable name declared more than once (names are case-insensitive)</description></item>
/// <item><term>PRJ-002 Error</term><description>variable name is empty, too long, not an IEC 61131-3 identifier, or a reserved word / standard function-block name</description></item>
/// <item><term>PRJ-003 Error</term><description>variable has no <c>dataType</c></description></item>
/// <item><term>PRJ-004 Error</term><description><c>kind</c> contradicts <c>dataType</c>/<c>initialValue</c> (instance types, constants)</description></item>
/// <item><term>PRJ-005 Error</term><description>device signal binds a variable that is not in the variable table</description></item>
/// <item><term>PRJ-006 Error</term><description>device signal direction contradicts the bound variable <c>kind</c></description></item>
/// <item><term>PRJ-007 Error</term><description>state machine <c>stateVariable</c> is undefined, not integer, or not writable</description></item>
/// <item><term>PRJ-008 Error</term><description>state machine references an undefined variable (active outputs, entry actions, transition conditions) or writes a read-only variable</description></item>
/// <item><term>PRJ-009 Error</term><description>verification scenario references or drives an undefined/invalid variable</description></item>
/// <item><term>PRJ-010 Warning</term><description><c>sourceRequirementIds</c> cites a requirement id that is not in the project</description></item>
/// <item><term>PRJ-011 Error</term><description>duplicate entity id (requirement, device, state machine, state, transition, scenario)</description></item>
/// <item><term>PRJ-012 Error</term><description>state machine topology is broken (no states, unknown initial/from/to state)</description></item>
/// </list>
/// REQ (requirement expected in the variable table):
/// <list type="table">
/// <item><term>REQ-001 Warning</term><description>requirement is not referenced by any project element (traceability gap)</description></item>
/// <item><term>REQ-002 Error/Warning</term><description>requirement expects a variable but no variable declares it (Error for <c>Io</c>, Warning otherwise)</description></item>
/// <item><term>REQ-003 Error</term><description>variables are traced to the requirement but none matches the category profile</description></item>
/// </list>
/// </para>
/// </summary>
public static class ProjectDiagnosticCodes
{
    // PRJ-*: variable table and project graph consistency.
    public const string DuplicateVariable = "PRJ-001";
    public const string InvalidVariableName = "PRJ-002";
    public const string MissingDataType = "PRJ-003";
    public const string KindUsageMismatch = "PRJ-004";
    public const string UnresolvedDeviceVariable = "PRJ-005";
    public const string SignalDirectionConflict = "PRJ-006";
    public const string UnresolvedStateVariable = "PRJ-007";
    public const string UnresolvedStateMachineVariable = "PRJ-008";
    public const string UnresolvedScenarioVariable = "PRJ-009";
    public const string UnknownRequirementReference = "PRJ-010";
    public const string DuplicateId = "PRJ-011";
    public const string BrokenStateMachineTopology = "PRJ-012";

    // REQ-*: requirement satisfiability against the variable table.
    public const string RequirementNotReferenced = "REQ-001";
    public const string RequirementNotInVariableTable = "REQ-002";
    public const string RequirementKindMismatch = "REQ-003";

    /// <summary>Element key prefixes used in <see cref="LadderDiagnostic.ElementId"/> so callers can locate a finding.</summary>
    public static class ElementKeys
    {
        public static string Variable(string name) => $"variable:{name}";
        public static string Requirement(string id) => $"requirement:{id}";
        public static string Device(string id) => $"device:{id}";
        public static string DeviceSignal(string deviceId, string signalName) => $"device:{deviceId}/signal:{signalName}";
        public static string StateMachine(string id) => $"stateMachine:{id}";
        public static string State(string machineId, string stateId) => $"stateMachine:{machineId}/state:{stateId}";
        public static string Transition(string machineId, string transitionId) => $"stateMachine:{machineId}/transition:{transitionId}";
        public static string Scenario(string id) => $"scenario:{id}";
        public static string ScenarioStep(string scenarioId, int index) => $"scenario:{scenarioId}/step:{index}";
        public static string ScenarioAssertion(string scenarioId, int stepIndex, int assertionIndex)
            => $"scenario:{scenarioId}/step:{stepIndex}/assertion:{assertionIndex}";
    }
}

/// <summary>IEC 61131-3 data-type classification shared by the project validator and the requirement gate.</summary>
public static class VariableTypeRules
{
    public static readonly IReadOnlySet<string> BooleanTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BOOL" };

    public static readonly IReadOnlySet<string> IntegerTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "SINT", "INT", "DINT", "LINT", "USINT", "UINT", "UDINT", "ULINT", "BYTE", "WORD", "DWORD", "LWORD"
    };

    public static readonly IReadOnlySet<string> TimerInstanceTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "TON", "TOF", "TP" };

    public static readonly IReadOnlySet<string> CounterInstanceTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CTU", "CTD", "CTUD" };

    public static bool IsBoolean(string? dataType) => dataType is not null && BooleanTypes.Contains(dataType.Trim());

    public static bool IsInteger(string? dataType) => dataType is not null && IntegerTypes.Contains(dataType.Trim());

    public static bool IsTimerInstance(string? dataType) => dataType is not null && TimerInstanceTypes.Contains(dataType.Trim());

    public static bool IsCounterInstance(string? dataType) => dataType is not null && CounterInstanceTypes.Contains(dataType.Trim());

    /// <summary>TRUE for variables the generated logic may write (internal, output, instance).</summary>
    public static bool IsWritable(VariableKind kind) => kind is VariableKind.Internal or VariableKind.Output or VariableKind.Instance;

    /// <summary>TRUE for variables a verification scenario may drive (inputs and internals; instances are left to logic).</summary>
    public static bool IsDrivable(VariableKind kind) => kind is VariableKind.Input or VariableKind.Internal;
}

/// <summary>
/// Outcome of <see cref="EngineeringProjectValidator.Validate"/>. <see cref="IsValid"/> is FALSE only when an
/// <c>Error</c> severity diagnostic was produced; warnings (for example PRJ-010 traceability gaps) still validate.
/// </summary>
public sealed record ProjectValidationResult(
    [property: JsonPropertyName("isValid")] bool IsValid,
    [property: JsonPropertyName("hasErrors")] bool HasErrors,
    [property: JsonPropertyName("diagnostics")] IReadOnlyList<LadderDiagnostic> Diagnostics,
    [property: JsonPropertyName("variableCount")] int VariableCount,
    [property: JsonPropertyName("requirementCount")] int RequirementCount,
    [property: JsonPropertyName("deviceCount")] int DeviceCount,
    [property: JsonPropertyName("stateMachineCount")] int StateMachineCount,
    [property: JsonPropertyName("scenarioCount")] int ScenarioCount,
    [property: JsonPropertyName("errorCount")] int ErrorCount,
    [property: JsonPropertyName("warningCount")] int WarningCount,
    [property: JsonPropertyName("summary")] string Summary)
{
    public IReadOnlyList<LadderDiagnostic> OfCode(string code)
        => Diagnostics.Where(d => string.Equals(d.Code, code, StringComparison.Ordinal)).ToList();
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RequirementGateStatus
{
    /// <summary>At least one variable traced to the requirement matches the category profile.</summary>
    Satisfied,
    /// <summary>No variable traces the requirement although the category expects one.</summary>
    Missing,
    /// <summary>Variables trace the requirement but none matches the category profile (kind / data type).</summary>
    KindMismatch,
    /// <summary>The category carries no variable expectation (documentation, other).</summary>
    NotApplicable
}

/// <summary>Per-requirement verdict of the <see cref="RequirementGate"/>.</summary>
public sealed record RequirementGateEntry(
    [property: JsonPropertyName("requirementId")] string RequirementId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("category")] RequirementCategory Category,
    [property: JsonPropertyName("status")] RequirementGateStatus Status,
    // Human-readable description of the variable profile expected for the requirement category.
    [property: JsonPropertyName("expectation")] string Expectation,
    [property: JsonPropertyName("tracedVariables")] IReadOnlyList<string> TracedVariables,
    [property: JsonPropertyName("matchedVariables")] IReadOnlyList<string> MatchedVariables,
    // Non-variable project elements (device signals, state machines, scenarios) that cite the requirement.
    [property: JsonPropertyName("citedElsewhere")] IReadOnlyList<string> CitedElsewhere);

/// <summary>Outcome of <see cref="RequirementGate.Evaluate"/>.</summary>
public sealed record RequirementGateResult(
    [property: JsonPropertyName("isSatisfied")] bool IsSatisfied,
    [property: JsonPropertyName("entries")] IReadOnlyList<RequirementGateEntry> Entries,
    [property: JsonPropertyName("diagnostics")] IReadOnlyList<LadderDiagnostic> Diagnostics,
    [property: JsonPropertyName("errorCount")] int ErrorCount,
    [property: JsonPropertyName("warningCount")] int WarningCount,
    [property: JsonPropertyName("summary")] string Summary)
{
    public bool HasErrors => ErrorCount > 0;

    public IReadOnlyList<LadderDiagnostic> OfCode(string code)
        => Diagnostics.Where(d => string.Equals(d.Code, code, StringComparison.Ordinal)).ToList();

    public RequirementGateEntry? FindEntry(string requirementId)
        => Entries.FirstOrDefault(e => string.Equals(e.RequirementId, requirementId, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Creates <see cref="LadderDiagnostic"/> instances for project-level findings.</summary>
internal static class ProjectDiagnosticFactory
{
    public static LadderDiagnostic Create(
        DiagnosticSeverity severity,
        string code,
        string message,
        string? elementId = null,
        string? requirementId = null)
        => new(severity, code, message, NetworkId: null, ElementId: elementId, RequirementId: requirementId);
}
