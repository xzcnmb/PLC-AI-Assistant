using System.Text.Json.Serialization;

namespace PlcMcp.Engineering.Ladder;

/// <summary>
/// Vendor-neutral Ladder Diagram (LD) intermediate representation (IR), schema version <see cref="LadderIrSchema.Version"/>.
/// <list type="bullet">
/// <item>A <see cref="LadderProgram"/> is an ordered list of <see cref="LadderNetwork"/>s (rungs). Networks execute top to bottom, once per PLC scan.</item>
/// <item>A network is a graph of <see cref="LadderElement"/> nodes joined by explicit <see cref="LadderConnection"/> edges between named ports.
/// Element order in <see cref="LadderNetwork.Elements"/> carries NO electrical meaning; only connections do.</item>
/// <item>There are exactly two port names: <see cref="LadderElement.InPort"/> ("In") and <see cref="LadderElement.OutPort"/> ("Out").</item>
/// <item>Branches are expressed purely by multiple connections: a fork is one Out feeding several Ins, a join is several Outs feeding one In.
/// There are no branch/join node types.</item>
/// <item>Layout coordinates are never stored here; the renderer computes them from the graph.</item>
/// </list>
/// Element port semantics (single source of truth: <see cref="LadderIrSchema.HasInPort"/> / <see cref="LadderIrSchema.HasOutPort"/>):
/// <list type="bullet">
/// <item><see cref="PowerRailLeft"/> (id <c>RAIL_L</c>): Out only. <see cref="PowerRailRight"/> (id <c>RAIL_R</c>): no connections; the renderer draws it.</item>
/// <item>Contacts and <see cref="Compare"/>: In → Out. They conduct power when their condition is true (used like a contact in the graph).</item>
/// <item>Coils (<see cref="OutputCoil"/>, <see cref="SetCoil"/>, <see cref="ResetCoil"/>, <see cref="NegatedCoil"/>): In only — rung terminals.</item>
/// <item>Blocks (timers, counters, <see cref="Move"/>, <see cref="Arithmetic"/>, <see cref="FunctionBlockCall"/>, <see cref="VendorInstruction"/>): In only — rung terminals,
/// EN-style: executed when power reaches In. Timer/counter results are read in other rungs through composite variable names
/// <c>{Instance}.Q</c>, <c>.ET</c>, <c>.CV</c>, <c>.QU</c>, <c>.QD</c>.</item>
/// <item><see cref="RungComment"/>: no ports, never connected.</item>
/// </list>
/// JSON: polymorphic on the <c>kind</c> property (discriminator = derived class name); property names are camelCase.
/// </summary>
public sealed record LadderProgram(
    [property: JsonPropertyName("programId")] string ProgramId,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("networks")] IReadOnlyList<LadderNetwork> Networks,
    [property: JsonPropertyName("schemaVersion")] string SchemaVersion = LadderIrSchema.Version);

public sealed record LadderNetwork(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("comment")] string? Comment,
    [property: JsonPropertyName("elements")] IReadOnlyList<LadderElement> Elements,
    [property: JsonPropertyName("connections")] IReadOnlyList<LadderConnection> Connections,
    [property: JsonPropertyName("sourceRequirementIds")] IReadOnlyList<string> SourceRequirementIds)
{
    /// <summary>Stable rail element ids used by every network; both rails are always present.</summary>
    public const string LeftRailId = "RAIL_L";
    public const string RightRailId = "RAIL_R";
}

/// <summary>A directed edge from an output port of one element to an input port of another.</summary>
public sealed record LadderConnection(
    [property: JsonPropertyName("from")] string FromElementId,
    [property: JsonPropertyName("fromPort")] string FromPort,
    [property: JsonPropertyName("to")] string ToElementId,
    [property: JsonPropertyName("toPort")] string ToPort);

/// <summary>
/// Base class of every ladder node. Non-positional on purpose: derived records add their own
/// <c>required</c> init properties; base properties are declared once here so that JSON names and
/// <c>required</c> enforcement apply to all kinds without redeclaration.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(PowerRailLeft), nameof(PowerRailLeft))]
[JsonDerivedType(typeof(PowerRailRight), nameof(PowerRailRight))]
[JsonDerivedType(typeof(NormallyOpenContact), nameof(NormallyOpenContact))]
[JsonDerivedType(typeof(NormallyClosedContact), nameof(NormallyClosedContact))]
[JsonDerivedType(typeof(PositiveEdgeContact), nameof(PositiveEdgeContact))]
[JsonDerivedType(typeof(NegativeEdgeContact), nameof(NegativeEdgeContact))]
[JsonDerivedType(typeof(OutputCoil), nameof(OutputCoil))]
[JsonDerivedType(typeof(SetCoil), nameof(SetCoil))]
[JsonDerivedType(typeof(ResetCoil), nameof(ResetCoil))]
[JsonDerivedType(typeof(NegatedCoil), nameof(NegatedCoil))]
[JsonDerivedType(typeof(TimerOn), nameof(TimerOn))]
[JsonDerivedType(typeof(TimerOff), nameof(TimerOff))]
[JsonDerivedType(typeof(TimerPulse), nameof(TimerPulse))]
[JsonDerivedType(typeof(CounterUp), nameof(CounterUp))]
[JsonDerivedType(typeof(CounterDown), nameof(CounterDown))]
[JsonDerivedType(typeof(CounterUpDown), nameof(CounterUpDown))]
[JsonDerivedType(typeof(Compare), nameof(Compare))]
[JsonDerivedType(typeof(Move), nameof(Move))]
[JsonDerivedType(typeof(Arithmetic), nameof(Arithmetic))]
[JsonDerivedType(typeof(FunctionBlockCall), nameof(FunctionBlockCall))]
[JsonDerivedType(typeof(VendorInstruction), nameof(VendorInstruction))]
[JsonDerivedType(typeof(RungComment), nameof(RungComment))]
public abstract record LadderElement
{
    /// <summary>The only two port names in the IR graph.</summary>
    public const string InPort = "In";
    public const string OutPort = "Out";

    /// <summary>Stable unique id within the network (rails use the fixed rail ids).</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary>
    /// Variable reference resolved against the project variable table. Required for contacts and coils (BOOL).
    /// Composite names such as <c>T1.Q</c> or <c>C1.CV</c> address timer/counter instance members.
    /// Null for rails, Compare, Move, Arithmetic, FunctionBlockCall (use Instance) and RungComment.
    /// </summary>
    [JsonPropertyName("variable")] public string? Variable { get; init; }

    [JsonPropertyName("comment")] public string? Comment { get; init; }

    /// <summary>Requirement ids (from the project requirement model) this element traces back to.</summary>
    [JsonPropertyName("sourceRequirementIds")] public IReadOnlyList<string> SourceRequirementIds { get; init; } = [];

    /// <summary>Free-form vendor extension bag (for example Mitsubishi device comments). Backends ignore keys they do not know.</summary>
    [JsonPropertyName("vendorExtensions")] public IReadOnlyDictionary<string, string>? VendorExtensions { get; init; }
}

// ---- Rails (exactly one of each per network) -------------------------------------------

public sealed record PowerRailLeft : LadderElement
{
    public static PowerRailLeft Create() => new() { Id = LadderNetwork.LeftRailId, Comment = "Left power rail" };
}

public sealed record PowerRailRight : LadderElement
{
    public static PowerRailRight Create() => new() { Id = LadderNetwork.RightRailId, Comment = "Right power rail" };
}

// ---- Contacts (In -> Out; Variable required, BOOL) ----------------------------------------

/// <summary>| | — conducts when Variable is TRUE.</summary>
public sealed record NormallyOpenContact : LadderElement;

/// <summary>|/| — conducts when Variable is FALSE.</summary>
public sealed record NormallyClosedContact : LadderElement;

/// <summary>|P| — conducts for one scan on a FALSE→TRUE edge of Variable.</summary>
public sealed record PositiveEdgeContact : LadderElement;

/// <summary>|N| — conducts for one scan on a TRUE→FALSE edge of Variable.</summary>
public sealed record NegativeEdgeContact : LadderElement;

// ---- Coils (In only; Variable required, BOOL) --------------------------------------------

/// <summary>( ) — Variable := In.</summary>
public sealed record OutputCoil : LadderElement;

/// <summary>(S) — Variable := TRUE when In.</summary>
public sealed record SetCoil : LadderElement;

/// <summary>(R) — Variable := FALSE when In.</summary>
public sealed record ResetCoil : LadderElement;

/// <summary>(/) — Variable := NOT In.</summary>
public sealed record NegatedCoil : LadderElement;

// ---- Function blocks (In only; EN-style execution) ---------------------------------------

/// <summary>IEC TON. <see cref="Instance"/> names the timer instance variable (kind Instance, type TON). Results: <c>{Instance}.Q</c> (BOOL), <c>{Instance}.ET</c> (TIME).</summary>
public sealed record TimerOn : LadderElement
{
    /// <summary>Preset duration: a TIME literal such as <c>T#3s</c>, <c>T#500ms</c>, <c>T#1m30s</c>, or a TIME variable name.</summary>
    [JsonPropertyName("preset")] public required string Preset { get; init; }
    [JsonPropertyName("instance")] public required string Instance { get; init; }
}

/// <summary>IEC TOF. <see cref="Instance"/> names the timer instance variable. Results: <c>{Instance}.Q</c>, <c>{Instance}.ET</c>.</summary>
public sealed record TimerOff : LadderElement
{
    [JsonPropertyName("preset")] public required string Preset { get; init; }
    [JsonPropertyName("instance")] public required string Instance { get; init; }
}

/// <summary>IEC TP. <see cref="Instance"/> names the timer instance variable. Results: <c>{Instance}.Q</c>, <c>{Instance}.ET</c>.</summary>
public sealed record TimerPulse : LadderElement
{
    [JsonPropertyName("preset")] public required string Preset { get; init; }
    [JsonPropertyName("instance")] public required string Instance { get; init; }
}

/// <summary>IEC CTU. <see cref="Instance"/> names the counter instance variable (kind Instance, type CTU). Results: <c>{Instance}.Q</c> (BOOL), <c>{Instance}.CV</c> (INT).</summary>
public sealed record CounterUp : LadderElement
{
    [JsonPropertyName("instance")] public required string Instance { get; init; }
    /// <summary>Preset value: an integer literal or INT variable name.</summary>
    [JsonPropertyName("preset")] public required string Preset { get; init; }
    /// <summary>Optional BOOL variable that resets CV to 0 when TRUE.</summary>
    [JsonPropertyName("reset")] public string? Reset { get; init; }
}

/// <summary>IEC CTD. Results: <c>{Instance}.Q</c>, <c>{Instance}.CV</c>. Counts FALSE→TRUE edges of In.</summary>
public sealed record CounterDown : LadderElement
{
    [JsonPropertyName("instance")] public required string Instance { get; init; }
    [JsonPropertyName("preset")] public required string Preset { get; init; }
    /// <summary>Optional BOOL variable that loads CV := PV when TRUE.</summary>
    [JsonPropertyName("load")] public string? Load { get; init; }
}

/// <summary>IEC CTUD. Results: <c>{Instance}.QU</c>, <c>{Instance}.QD</c> (BOOL), <c>{Instance}.CV</c> (INT). Counts FALSE→TRUE edges of In (CU) and of <see cref="CountDown"/> (CD).</summary>
public sealed record CounterUpDown : LadderElement
{
    [JsonPropertyName("instance")] public required string Instance { get; init; }
    [JsonPropertyName("preset")] public required string Preset { get; init; }
    /// <summary>Optional BOOL variable driving the count-down input CD.</summary>
    [JsonPropertyName("countDown")] public string? CountDown { get; init; }
    [JsonPropertyName("reset")] public string? Reset { get; init; }
    [JsonPropertyName("load")] public string? Load { get; init; }
}

// ---- Data blocks (In only; EN-style execution) -------------------------------------------

/// <summary>Comparison used as a contact: In → Out conducts when <c>OperandA Operator OperandB</c> is true. Operator ∈ <see cref="Operators"/> (EQ, NE, GT, GE, LT, LE).</summary>
public sealed record Compare : LadderElement
{
    [JsonPropertyName("operator")] public required string Operator { get; init; }
    /// <summary>Variable name or literal (integer / real / quoted string).</summary>
    [JsonPropertyName("operandA")] public required string OperandA { get; init; }
    [JsonPropertyName("operandB")] public required string OperandB { get; init; }
    public static readonly string[] Operators = ["EQ", "NE", "GT", "GE", "LT", "LE"];
}

/// <summary>MOVE: Target := Source when In is TRUE. Source may be a variable or literal; Target must be a writable variable.</summary>
public sealed record Move : LadderElement
{
    [JsonPropertyName("source")] public required string Source { get; init; }
    [JsonPropertyName("target")] public required string Target { get; init; }
}

/// <summary>Arithmetic: Target := OperandA Operator OperandB when In is TRUE. Operator ∈ ADD, SUB, MUL, DIV, MOD.</summary>
public sealed record Arithmetic : LadderElement
{
    [JsonPropertyName("operator")] public required string Operator { get; init; }
    [JsonPropertyName("operandA")] public required string OperandA { get; init; }
    [JsonPropertyName("operandB")] public required string OperandB { get; init; }
    [JsonPropertyName("target")] public required string Target { get; init; }
    public static readonly string[] Operators = ["ADD", "SUB", "MUL", "DIV", "MOD"];
}

/// <summary>Call of a function block when In is TRUE. <see cref="Instance"/> is the instance variable name; <see cref="Arguments"/> maps formal parameter names to variable names or literals.</summary>
public sealed record FunctionBlockCall : LadderElement
{
    /// <summary>Function block type name (for example <c>RS</c>, <c>SR</c>, <c>CTU</c> or a user FB).</summary>
    [JsonPropertyName("blockType")] public required string BlockType { get; init; }
    [JsonPropertyName("instance")] public required string Instance { get; init; }
    [JsonPropertyName("arguments")] public IReadOnlyDictionary<string, string> Arguments { get; init; } = new Dictionary<string, string>();
}

/// <summary>Vendor-specific instruction with no IR equivalent. Backends that do not recognise <see cref="InstructionCode"/> for their <see cref="Vendor"/> must reject it with an Error diagnostic, never silently drop it.</summary>
public sealed record VendorInstruction : LadderElement
{
    /// <summary>Vendor tag the instruction is written for: Siemens, Omron, Mitsubishi or CODESYS.</summary>
    [JsonPropertyName("vendor")] public required string Vendor { get; init; }
    [JsonPropertyName("instructionCode")] public required string InstructionCode { get; init; }
    [JsonPropertyName("operands")] public IReadOnlyList<string> Operands { get; init; } = [];
}

/// <summary>Free text attached to a network; not connected to the power flow.</summary>
public sealed record RungComment : LadderElement
{
    [JsonPropertyName("text")] public required string Text { get; init; }
}

/// <summary>Static helpers and constants shared by IR producers and consumers.</summary>
public static class LadderIrSchema
{
    public const string Version = "1.0";

    /// <summary>All element kinds declared by the IR, keyed by JSON discriminator name.</summary>
    public static readonly IReadOnlyDictionary<string, Type> ElementTypes = new Dictionary<string, Type>(StringComparer.Ordinal)
    {
        [nameof(PowerRailLeft)] = typeof(PowerRailLeft),
        [nameof(PowerRailRight)] = typeof(PowerRailRight),
        [nameof(NormallyOpenContact)] = typeof(NormallyOpenContact),
        [nameof(NormallyClosedContact)] = typeof(NormallyClosedContact),
        [nameof(PositiveEdgeContact)] = typeof(PositiveEdgeContact),
        [nameof(NegativeEdgeContact)] = typeof(NegativeEdgeContact),
        [nameof(OutputCoil)] = typeof(OutputCoil),
        [nameof(SetCoil)] = typeof(SetCoil),
        [nameof(ResetCoil)] = typeof(ResetCoil),
        [nameof(NegatedCoil)] = typeof(NegatedCoil),
        [nameof(TimerOn)] = typeof(TimerOn),
        [nameof(TimerOff)] = typeof(TimerOff),
        [nameof(TimerPulse)] = typeof(TimerPulse),
        [nameof(CounterUp)] = typeof(CounterUp),
        [nameof(CounterDown)] = typeof(CounterDown),
        [nameof(CounterUpDown)] = typeof(CounterUpDown),
        [nameof(Compare)] = typeof(Compare),
        [nameof(Move)] = typeof(Move),
        [nameof(Arithmetic)] = typeof(Arithmetic),
        [nameof(FunctionBlockCall)] = typeof(FunctionBlockCall),
        [nameof(VendorInstruction)] = typeof(VendorInstruction),
        [nameof(RungComment)] = typeof(RungComment)
    };

    /// <summary>Discriminator name of an element instance (equals its class name by convention).</summary>
    public static string KindOf(LadderElement element) => element.GetType().Name;

    /// <summary>True when the element owns an "In" port that must be fed by a connection.</summary>
    public static bool HasInPort(LadderElement element) => element is not (PowerRailLeft or RungComment);

    /// <summary>True when the element owns an "Out" port that can feed further elements.</summary>
    public static bool HasOutPort(LadderElement element) => element is
        PowerRailLeft or NormallyOpenContact or NormallyClosedContact or PositiveEdgeContact or NegativeEdgeContact or Compare;

    /// <summary>True for elements that pass power through conditionally (In → Out).</summary>
    public static bool ConductsPower(LadderElement element) => HasInPort(element) && HasOutPort(element);

    /// <summary>True for elements that end a rung path (In only).</summary>
    public static bool IsTerminal(LadderElement element) => HasInPort(element) && !HasOutPort(element);

    /// <summary>Variable members that timer/counter instances expose as composite variables (<c>{Instance}.{member}</c>).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> InstanceMembers = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        [nameof(TimerOn)] = ["Q", "ET"],
        [nameof(TimerOff)] = ["Q", "ET"],
        [nameof(TimerPulse)] = ["Q", "ET"],
        [nameof(CounterUp)] = ["Q", "CV"],
        [nameof(CounterDown)] = ["Q", "CV"],
        [nameof(CounterUpDown)] = ["QU", "QD", "CV"]
    };

    /// <summary>JSON options for <see cref="LadderProgram"/>; stable, deterministic and reusable.</summary>
    public static System.Text.Json.JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // Enums (DiagnosticSeverity, LadderValueKind, ContactForm ...) round-trip as readable strings,
        // never as opaque integers, so IR files stay diffable and vendor-neutral.
        Converters = { new JsonStringEnumConverter() }
    };
}
