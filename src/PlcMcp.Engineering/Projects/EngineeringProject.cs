using System.Text.Json.Serialization;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Projects;

/// <summary>
/// Vendor-neutral engineering domain model (architecture doc Phase 2): WHAT the PLC must do, independent of any IDE.
/// Generators (<c>StateMachineLadderGenerator</c>, <c>DeviceLadderGenerator</c>) turn an <see cref="EngineeringProject"/>
/// into a <see cref="LadderProgram"/>; vendor backends (<c>PlcMcp.Engineering.Backends</c>) then emit IDE-specific files.
/// JSON: camelCase property names, enums as strings; every entity traces back to requirement ids.
/// </summary>
public static class EngineeringProjectSchema
{
    public const string Version = "1.0";

    public static System.Text.Json.JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum VariableKind { Input, Output, Internal, Instance, Constant }

/// <summary>
/// A tag in the project variable table. <see cref="DataType"/> is an IEC 61131-3 name (BOOL, INT, DINT, REAL, TIME, STRING)
/// or a function-block instance type (TON, TOF, TP, CTU, CTD, CTUD, RS, SR, R_TRIG, F_TRIG) with <see cref="Kind"/> = Instance.
/// <see cref="Address"/> is an optional vendor address hint; backends may map names to their own addressing when absent.
/// </summary>
public sealed record VariableDefinition
{
    public static readonly IReadOnlySet<string> StandardInstanceTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "TON", "TOF", "TP", "CTU", "CTD", "CTUD", "RS", "SR", "R_TRIG", "F_TRIG", "SEMA", "CTR"
    };

    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("dataType")] public required string DataType { get; init; }
    [JsonPropertyName("kind")] public VariableKind Kind { get; init; } = VariableKind.Internal;
    /// <summary>Initial value as text interpreted against <see cref="DataType"/> ("true", "0", "1.5", "T#1s", "'text'").</summary>
    [JsonPropertyName("initialValue")] public string? InitialValue { get; init; }
    [JsonPropertyName("address")] public string? Address { get; init; }
    [JsonPropertyName("comment")] public string? Comment { get; init; }
    [JsonPropertyName("sourceRequirementIds")] public IReadOnlyList<string> SourceRequirementIds { get; init; } = [];

    public bool IsStandardInstanceType => Kind == VariableKind.Instance || StandardInstanceTypes.Contains(DataType);
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RequirementCategory { Functional, Safety, Interlock, Sequencing, Timing, Hmi, Io, Documentation, Other }

/// <summary>A single verifiable requirement from the specification. Ids are referenced from every generated element.</summary>
public sealed record RequirementDefinition
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("category")] public RequirementCategory Category { get; init; } = RequirementCategory.Functional;
    /// <summary>1 = highest.</summary>
    [JsonPropertyName("priority")] public int Priority { get; init; } = 100;
    /// <summary>Observable, testable statements; each should map to at least one <see cref="VerificationScenario"/> assertion.</summary>
    [JsonPropertyName("acceptanceCriteria")] public IReadOnlyList<string> AcceptanceCriteria { get; init; } = [];
    /// <summary>Provenance such as <c>spec.pdf#page=12</c> or <c>chat#3</c>.</summary>
    [JsonPropertyName("sourceRefs")] public IReadOnlyList<string> SourceRefs { get; init; } = [];
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DeviceKind { Sensor, Actuator, Valve, Motor, Drive, Hmi, Safety, Other }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SignalDirection { Input, Output, InOut }

/// <summary>One wire of a device bound to a project variable.</summary>
public sealed record DeviceSignal
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("variable")] public required string Variable { get; init; }
    [JsonPropertyName("direction")] public SignalDirection Direction { get; init; } = SignalDirection.Input;
    [JsonPropertyName("dataType")] public string DataType { get; init; } = "BOOL";
    /// <summary>Vendor address hint, for example <c>%I0.0</c>, <c>CIO 0.00</c>, <c>X10</c>.</summary>
    [JsonPropertyName("address")] public string? Address { get; init; }
    [JsonPropertyName("comment")] public string? Comment { get; init; }
}

/// <summary>A physical device (sensor, actuator, …) whose signals appear in the variable table.</summary>
public sealed record DeviceDefinition
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("kind")] public DeviceKind Kind { get; init; } = DeviceKind.Other;
    [JsonPropertyName("signals")] public IReadOnlyList<DeviceSignal> Signals { get; init; } = [];
    [JsonPropertyName("sourceRequirementIds")] public IReadOnlyList<string> SourceRequirementIds { get; init; } = [];
}

/// <summary>
/// Grammar of <see cref="StateTransition.Condition"/> (also accepted by interlock expressions in device generators).
/// Case-insensitive keywords; <c>//</c> starts a line comment; whitespace is insignificant.
/// </summary>
public static class ConditionExpression
{
    public const string Grammar = """
        condition   := or
        or          := and ( ('OR' | '||') and )*
        and         := unary ( ('AND' | '&&') unary )*
        unary       := ('NOT' | '!') unary | primary
        primary     := '(' or ')' | edge | comparison | operand
        edge        := ('R_EDGE' | 'R_TRIG') '(' operand ')'      (rising)
                    | ('F_EDGE' | 'F_TRIG' | 'FAL') '(' operand ')'  (falling)
        comparison  := operand ( ('=' | '<>' | '!=' | '<' | '<=' | '>' | '>=') operand )?
        operand     := IDENTIFIER | LITERAL
        LITERAL     := true | false | INTEGER | REAL | 'text' | TIME_LITERAL (e.g. T#3s)
        IDENTIFIER  := [A-Za-z_][A-Za-z0-9_]* ( '.' [A-Za-z_][A-Za-z0-9_]* )*   (dot = instance member, e.g. T1.Q)
        A bare BOOL operand is a normally-open contact; 'NOT x' is a normally-closed contact.
        """;

    public static readonly string[] ComparisonOperators = ["=", "<>", "!=", "<=", ">=", "<", ">"];
}

/// <summary>A state of a <see cref="StateMachineDefinition"/>. Outputs listed in <see cref="ActiveOutputs"/> are TRUE while it is active.</summary>
public sealed record StateDefinition
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("activeOutputs")] public IReadOnlyList<string> ActiveOutputs { get; init; } = [];
    /// <summary>One-time actions on entry, written <c>Target := Source</c> (Move) or <c>Target := true|false</c> (Set/Reset).</summary>
    [JsonPropertyName("entryActions")] public IReadOnlyList<string> EntryActions { get; init; } = [];
}

/// <summary>Transition between states. Among enabled transitions of the active state the lowest <see cref="Priority"/> wins.</summary>
public sealed record StateTransition
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("fromStateId")] public required string FromStateId { get; init; }
    [JsonPropertyName("toStateId")] public required string ToStateId { get; init; }
    /// <summary>Boolean expression in <see cref="ConditionExpression.Grammar"/> form, for example <c>Start AND NOT Fault</c>.</summary>
    [JsonPropertyName("condition")] public required string Condition { get; init; }
    [JsonPropertyName("priority")] public int Priority { get; init; } = 100;
    [JsonPropertyName("sourceRequirementIds")] public IReadOnlyList<string> SourceRequirementIds { get; init; } = [];
}

/// <summary>Step/grafcet style state machine. The generator writes the active state number to <see cref="StateVariable"/> (INT).</summary>
public sealed record StateMachineDefinition
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
    /// <summary>INT variable holding the active state number (1-based index of <see cref="States"/> unless overridden by the generator).</summary>
    [JsonPropertyName("stateVariable")] public required string StateVariable { get; init; }
    [JsonPropertyName("initialStateId")] public required string InitialStateId { get; init; }
    [JsonPropertyName("states")] public IReadOnlyList<StateDefinition> States { get; init; } = [];
    [JsonPropertyName("transitions")] public IReadOnlyList<StateTransition> Transitions { get; init; } = [];
    [JsonPropertyName("sourceRequirementIds")] public IReadOnlyList<string> SourceRequirementIds { get; init; } = [];
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AssertionOperator { IsTrue, IsFalse, Equals, NotEquals, GreaterThan, GreaterOrEqual, LessThan, LessOrEqual, Changed, Unchanged }

public sealed record ScenarioAssertion
{
    [JsonPropertyName("variable")] public required string Variable { get; init; }
    [JsonPropertyName("operator")] public AssertionOperator Operator { get; init; } = AssertionOperator.Equals;
    /// <summary>Literal text interpreted against the variable's data type; null for IsTrue/IsFalse/Changed/Unchanged.</summary>
    [JsonPropertyName("expected")] public string? Expected { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
    [JsonPropertyName("sourceRequirementIds")] public IReadOnlyList<string> SourceRequirementIds { get; init; } = [];
}

public sealed record ScenarioStep
{
    [JsonPropertyName("comment")] public string? Comment { get; init; }
    [JsonPropertyName("setInputs")] public IReadOnlyDictionary<string, string> SetInputs { get; init; } = new Dictionary<string, string>();
    /// <summary>Scans executed after applying <see cref="SetInputs"/> before assertions run (≥ 1). Larger values let timers elapse.</summary>
    [JsonPropertyName("settleScans")] public int SettleScans { get; init; } = 1;
    [JsonPropertyName("assertions")] public IReadOnlyList<ScenarioAssertion> Assertions { get; init; } = [];
}

/// <summary>Offline verification scenario executed by <c>LadderScenarioRunner</c> against the level-1 simulator.</summary>
public sealed record VerificationScenario
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("initialInputs")] public IReadOnlyDictionary<string, string> InitialInputs { get; init; } = new Dictionary<string, string>();
    [JsonPropertyName("steps")] public IReadOnlyList<ScenarioStep> Steps { get; init; } = [];
    [JsonPropertyName("sourceRequirementIds")] public IReadOnlyList<string> SourceRequirementIds { get; init; } = [];
}

/// <summary>Output of a generator (<c>StateMachineLadderGenerator</c>, <c>DeviceLadderGenerator</c>, <c>LadderProgramBuilder</c>).</summary>
public sealed record LadderGenerationResult(
    LadderProgram Program,
    IReadOnlyList<VariableDefinition> Variables,
    IReadOnlyList<LadderDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>The vendor-neutral project: variables, requirements, devices, state machines and verification scenarios.</summary>
public sealed record EngineeringProject
{
    [JsonPropertyName("projectId")] public required string ProjectId { get; init; }
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("schemaVersion")] public string SchemaVersion { get; init; } = EngineeringProjectSchema.Version;
    [JsonPropertyName("variables")] public IReadOnlyList<VariableDefinition> Variables { get; init; } = [];
    [JsonPropertyName("requirements")] public IReadOnlyList<RequirementDefinition> Requirements { get; init; } = [];
    [JsonPropertyName("devices")] public IReadOnlyList<DeviceDefinition> Devices { get; init; } = [];
    [JsonPropertyName("stateMachines")] public IReadOnlyList<StateMachineDefinition> StateMachines { get; init; } = [];
    [JsonPropertyName("scenarios")] public IReadOnlyList<VerificationScenario> Scenarios { get; init; } = [];
    /// <summary>Ladder programs already in the project (hand-authored or a previous generation snapshot).</summary>
    [JsonPropertyName("programs")] public IReadOnlyList<LadderProgram> Programs { get; init; } = [];

    public VariableDefinition? FindVariable(string name)
        => Variables.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.Ordinal));

    public RequirementDefinition? FindRequirement(string id)
        => Requirements.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
}
