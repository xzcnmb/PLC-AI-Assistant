using System.Globalization;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Testing.Simulation;

internal enum ExecRole
{
    Rail,
    Conductor,
    ContactNo,
    ContactNc,
    Coil,
    SetCoil,
    ResetCoil,
    TimerOn,
    TimerOff,
    TimerPulse,
    CounterUp
}

/// <summary>One executable IR node with resolved predecessors and successors in scan order.</summary>
internal sealed class ExecNode
{
    public required string Id { get; init; }
    public required int Order { get; init; }
    public required LadderElementKind Kind { get; init; }
    public required ExecRole Role { get; init; }
    public string? Variable { get; init; }
    public int PresetMs { get; init; }
    public int? TimerStartedAtMs { get; set; }
    public bool TimerPreviousInput { get; set; }
    public int CounterPreset { get; init; }
    public int CounterValue { get; set; }
    public bool CounterPreviousCu { get; set; }
    public List<ExecNode> CounterCuInputs { get; } = new();
    public List<ExecNode> CounterResetInputs { get; } = new();
    public List<ExecNode> Preds { get; } = new();
    public List<ExecNode> Succs { get; } = new();
    public bool State { get; set; }
}

/// <summary>
/// Compiles a <see cref="LadderProgram"/> into a deterministic Boolean execution graph for the
/// Level 1 subset and evaluates one scan per call.
///
/// Supported node kinds and their exact scan semantics:
/// <list type="bullet">
/// <item><description><c>PowerRailLeft</c>: always energized (logic source).</description></item>
/// <item><description><c>PowerRailRight</c>, <c>Branch</c>, <c>BranchJoin</c>, <c>RungComment</c>:
/// pure conductors; energized when any incoming wire is energized.</description></item>
/// <item><description><c>NormallyOpenContact</c>: conducts when energized from the rung side and
/// the referenced Bool variable is <c>true</c>.</description></item>
/// <item><description><c>NormallyClosedContact</c>: conducts when energized and the variable is
/// <c>false</c>.</description></item>
/// <item><description><c>OutputCoil</c>: writes <c>true</c> to its variable when energized,
/// <c>false</c> when de-energized, at its evaluation point within the scan.</description></item>
/// <item><description><c>SetCoil</c>: writes <c>true</c> only when energized; holds the variable
/// otherwise. <c>ResetCoil</c>: writes <c>false</c> only when energized; holds otherwise.
/// When set and reset are both energized in one scan, the coil evaluated later in graph order
/// wins; graph order is networks in IR order, then a topological order inside each network with
/// ties broken by IR node order. No implicit priority beyond this documented order.</description></item>
/// <item><description><c>TimerOn</c>: requires a Boolean output <c>variable</c> and a non-negative
/// integer <c>parameters.presetMs</c>. Its input is rung energization; elapsed time advances only
/// at scan boundaries. Q turns on at the first scan where <c>timeMs - risingTimeMs &gt;= presetMs</c>,
/// and turns off/reset immediately when input is de-energized. When the node declares ports they must
/// be exactly the Boolean <c>IN</c> input and <c>Q</c> output (same rule as TOF/TP); illegal
/// directions and duplicates are rejected. An undeclared port set is the legacy IR0 shape and stays
/// accepted. On wires, <c>IN</c>/<c>in</c> are input aliases and <c>Q</c>/<c>out</c> are output
/// aliases (legacy alias: <c>in</c> == IN, <c>out</c> == Q); unnamed pins are accepted for the
/// legacy shape. Numeric elapsed-time pins (<c>ET</c>, <c>PT</c>, <c>CV</c>, any casing) are never
/// approximated as Boolean: they fail closed with <c>E_SIM_TON_NUMERIC_PIN_UNSUPPORTED</c>, and any
/// other unknown pin fails with the input/output pin errors.</description></item>
/// <item><description><c>TimerOff</c> and <c>TimerPulse</c>: require a Boolean output
/// <c>variable</c>, a non-negative integer <c>parameters.presetMs</c>, and exactly the Boolean
/// <c>IN</c> input and <c>Q</c> output pins. TOF asserts immediately and delays deassertion after
/// IN drops; TP emits one non-retriggerable pulse per sampled rising edge. Time advances only at
/// scan boundaries. Only Boolean Q is modeled; elapsed-time values are rejected.</description></item>
/// <item><description><c>CounterUp</c>: requires ports <c>CU</c>/<c>R</c> (in) and <c>Q</c>/<c>CV</c>
/// (out), exactly one CU connection, at most one R connection, a Boolean Q name in
/// <c>variable</c>, and one non-negative integer <c>parameters.PV</c>. R dominates counting;
/// otherwise a rising CU edge increments a saturating internal count. Q is true when count is
/// at least PV. Numeric CV is not represented by this Boolean slice and any CV wire is rejected.
/// </description></item>
/// </list>
///
/// Every other node kind (edge contacts, negated coils, CTD/CTUD counters, compare, move,
/// arithmetic, function blocks, vendor instructions) is rejected with
/// <c>E_SIM_UNSUPPORTED_NODE</c> instead of being approximated. Cyclic wire graphs are rejected
/// with <c>E_SIM_CYCLE</c>. Port identifiers on rails, branches, contacts, and coils are not
/// interpreted; the slice uses node-level connectivity, matching the renderer's IR021 tolerance.
/// Function-block wires do interpret pins: TOF/TP and CTU require their exact declared pins, and
/// TON accepts the canonical IN/Q plus the documented legacy aliases while rejecting numeric
/// ET/PT/CV wiring.
/// </summary>
internal sealed class CompiledLadderProgram
{
    private const int InternalBudget = SimulationLimits.MaxNodes;

    private CompiledLadderProgram(
        List<EngineeringDiagnostic> diagnostics,
        List<ExecNode> evalOrder,
        List<string> contactVariables,
        List<string> coilVariables)
    {
        Diagnostics = diagnostics;
        EvalOrder = evalOrder;
        ContactVariables = contactVariables;
        CoilVariables = coilVariables;
    }

    public IReadOnlyList<EngineeringDiagnostic> Diagnostics { get; }
    public IReadOnlyList<ExecNode> EvalOrder { get; }
    /// <summary>Variables read by contacts (deduplicated, first-occurrence order).</summary>
    public IReadOnlyList<string> ContactVariables { get; }
    /// <summary>Variables written by coils (deduplicated, first-occurrence order).</summary>
    public IReadOnlyList<string> CoilVariables { get; }
    public bool HasErrors => Diagnostics.Any(x => x.Severity == DiagnosticSeverity.Error);

    public static CompiledLadderProgram Compile(LadderProgram program)
    {
        var diagnostics = new List<EngineeringDiagnostic>();
        var evalOrder = new List<ExecNode>();
        var contactVariables = new List<string>();
        var coilVariables = new List<string>();
        var seenContact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenCoil = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int order = 0;

        // Count the complete input before allocating execution graphs. Counting raw nodes
        // also prevents invalid/unsupported entries from bypassing the aggregate limit.
        long totalNodes = 0;
        foreach (var network in program.Networks ?? Array.Empty<LadderNetwork>())
        {
            totalNodes = checked(totalNodes + (network?.Nodes?.Count ?? 0));
            if (totalNodes <= SimulationLimits.MaxTotalNodes) continue;
            diagnostics.Add(new("E_SIM_NODE_BUDGET",
                $"Program exceeds the offline simulation budget of {SimulationLimits.MaxTotalNodes} total nodes across all networks.", "networks"));
            return new CompiledLadderProgram(diagnostics, evalOrder, contactVariables, coilVariables);
        }

        foreach (var network in program.Networks ?? Array.Empty<LadderNetwork>())
        {
            if (network is null)
            {
                diagnostics.Add(new("E_SIM_NULL_NETWORK", "A network entry must not be null.", "networks"));
                continue;
            }

            var nodes = new List<ExecNode>();
            var byId = new Dictionary<string, ExecNode>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in network.Nodes ?? Array.Empty<LadderNode>())
            {
                if (node is null)
                {
                    diagnostics.Add(new("E_SIM_NULL_ENTRY", "A node entry must not be null.", $"networks[{network.Id}].nodes"));
                    continue;
                }

                if (string.IsNullOrWhiteSpace(node.Id))
                {
                    diagnostics.Add(new("E_SIM_NODE_ID_REQUIRED", "Node id is required.", $"networks[{network.Id}].nodes"));
                    continue;
                }

                if (byId.ContainsKey(node.Id))
                {
                    diagnostics.Add(new("E_SIM_DUPLICATE_NODE", $"Node '{node.Id}' is duplicated.", $"networks[{network.Id}]"));
                    continue;
                }

                var path = $"networks[{network.Id}].nodes[{node.Id}]";
                var role = MapRole(node.Kind);
                if (role is null)
                {
                    diagnostics.Add(new("E_SIM_UNSUPPORTED_NODE",
                        $"Node '{node.Id}' has kind '{node.Kind}', which is outside the documented Level 1 Boolean subset; it is rejected instead of approximated.",
                        path));
                    continue;
                }

                if (RequiresOperand(node.Kind) && string.IsNullOrWhiteSpace(node.Variable))
                    diagnostics.Add(new("E_SIM_VARIABLE_REQUIRED", $"{node.Kind} requires a variable reference.", path));

                int? timerPresetMs = node.Kind is LadderElementKind.TimerOn or LadderElementKind.TimerOff or LadderElementKind.TimerPulse
                    ? ReadTimerPreset(node, path, node.Kind, diagnostics)
                    : null;
                if (node.Kind is LadderElementKind.TimerOff or LadderElementKind.TimerPulse)
                    ValidateBooleanTimerPorts(node, path, diagnostics);
                // Legacy IR0 TON nodes declared no ports; only a declared port set is constrained
                // to exactly IN/Q, so the ports-less legacy shape keeps compiling.
                else if (node.Kind == LadderElementKind.TimerOn && node.Ports is { Count: > 0 })
                    ValidateBooleanTimerPorts(node, path, diagnostics);
                int? counterPreset = node.Kind == LadderElementKind.CounterUp
                    ? ReadCtuPreset(node, path, diagnostics)
                    : null;
                if (node.Kind == LadderElementKind.CounterUp)
                    ValidateCtuPorts(node, path, diagnostics);

                if (role is ExecRole.ContactNo or ExecRole.ContactNc && !string.IsNullOrWhiteSpace(node.Variable) && seenContact.Add(node.Variable))
                    contactVariables.Add(node.Variable);
                if (role is ExecRole.Coil or ExecRole.SetCoil or ExecRole.ResetCoil or ExecRole.TimerOn or ExecRole.TimerOff or ExecRole.TimerPulse or ExecRole.CounterUp && !string.IsNullOrWhiteSpace(node.Variable) && seenCoil.Add(node.Variable))
                    coilVariables.Add(node.Variable);

                var exec = new ExecNode
                {
                    Id = node.Id,
                    Order = order++,
                    Kind = node.Kind,
                    Role = role.Value,
                    Variable = node.Variable,
                    PresetMs = timerPresetMs ?? 0,
                    CounterPreset = counterPreset ?? 0
                };
                nodes.Add(exec);
                byId[node.Id] = exec;
            }

            if (nodes.Count > InternalBudget)
            {
                diagnostics.Add(new("E_SIM_NODE_BUDGET", $"Network '{network.Id}' exceeds the {InternalBudget} node simulation budget.", $"networks[{network.Id}]"));
                continue;
            }

            var edgeKeys = new HashSet<string>(StringComparer.Ordinal);
            var counterInputConnections = new Dictionary<(ExecNode Node, string Pin), int>();
            var timerInputConnections = new Dictionary<ExecNode, int>();
            foreach (var connection in network.Connections ?? Array.Empty<LadderConnection>())
            {
                if (connection is null)
                {
                    diagnostics.Add(new("E_SIM_NULL_ENTRY", "A connection entry must not be null.", $"networks[{network.Id}].connections"));
                    continue;
                }

                var path = $"networks[{network.Id}].connections[{connection.Id}]";
                if (!byId.TryGetValue(connection.SourceNodeId ?? string.Empty, out var source)
                    || !byId.TryGetValue(connection.TargetNodeId ?? string.Empty, out var target))
                {
                    diagnostics.Add(new("E_SIM_UNKNOWN_NODE", $"Connection '{connection.Id}' references an unknown node.", path));
                    continue;
                }

                var key = string.Concat(
                    source.Id.ToLowerInvariant(), "\u0000", (connection.SourcePortId ?? string.Empty).ToLowerInvariant(),
                    "\u0000", target.Id.ToLowerInvariant(), "\u0000", (connection.TargetPortId ?? string.Empty).ToLowerInvariant());
                if (source == target)
                {
                    if (!edgeKeys.Add(key)) continue;
                    diagnostics.Add(new("E_SIM_CYCLE", $"Connection '{connection.Id}' connects node '{source.Id}' to itself.", path));
                    continue;
                }

                if (!edgeKeys.Add(key)) continue;
                if (target.Role == ExecRole.CounterUp)
                {
                    string targetPin = connection.TargetPortId ?? string.Empty;
                    if (string.Equals(targetPin, "CU", StringComparison.OrdinalIgnoreCase))
                    {
                        target.CounterCuInputs.Add(source);
                        counterInputConnections[(target, "CU")] = counterInputConnections.GetValueOrDefault((target, "CU")) + 1;
                    }
                    else if (string.Equals(targetPin, "R", StringComparison.OrdinalIgnoreCase))
                    {
                        target.CounterResetInputs.Add(source);
                        counterInputConnections[(target, "R")] = counterInputConnections.GetValueOrDefault((target, "R")) + 1;
                    }
                    else
                    {
                        diagnostics.Add(new("E_SIM_CTU_INPUT_PIN", $"CTU input connection must target CU or R; found '{targetPin}'.", path));
                    }
                }

                if (target.Role is ExecRole.TimerOff or ExecRole.TimerPulse)
                {
                    string targetPin = connection.TargetPortId ?? string.Empty;
                    if (string.Equals(targetPin, "IN", StringComparison.OrdinalIgnoreCase))
                        timerInputConnections[target] = timerInputConnections.GetValueOrDefault(target) + 1;
                    else
                        diagnostics.Add(new("E_SIM_TIMER_INPUT_PIN", $"{target.Kind} input connection must target IN; found '{targetPin}'.", path));
                }

                // TON input wire: canonical IN, legacy alias in == IN, unnamed for the ports-less
                // legacy shape; numeric ET/PT/CV targets fail closed.
                if (target.Role == ExecRole.TimerOn)
                {
                    string targetPin = connection.TargetPortId ?? string.Empty;
                    if (IsNumericTimerPin(targetPin))
                        diagnostics.Add(new("E_SIM_TON_NUMERIC_PIN_UNSUPPORTED", NumericTimerPinMessage(targetPin), path));
                    else if (targetPin.Length > 0 && !string.Equals(targetPin, "IN", StringComparison.OrdinalIgnoreCase))
                        diagnostics.Add(new("E_SIM_TIMER_INPUT_PIN", $"{target.Kind} input connection must target IN; found '{targetPin}'.", path));
                }

                if (source.Role is ExecRole.TimerOff or ExecRole.TimerPulse
                    && !string.Equals(connection.SourcePortId, "Q", StringComparison.OrdinalIgnoreCase))
                {
                    string sourcePin = connection.SourcePortId ?? string.Empty;
                    diagnostics.Add(new("E_SIM_TIMER_OUTPUT_PIN", $"{source.Kind} output connection must use Q; found '{sourcePin}'.", path));
                }

                // TON output wire: canonical Q, legacy alias out == Q, unnamed for the ports-less
                // legacy shape; only a Boolean Q leaves a TON, so numeric source pins fail closed.
                if (source.Role == ExecRole.TimerOn)
                {
                    string sourcePin = connection.SourcePortId ?? string.Empty;
                    if (IsNumericTimerPin(sourcePin))
                        diagnostics.Add(new("E_SIM_TON_NUMERIC_PIN_UNSUPPORTED", NumericTimerPinMessage(sourcePin), path));
                    else if (sourcePin.Length > 0
                        && !string.Equals(sourcePin, "Q", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(sourcePin, "out", StringComparison.OrdinalIgnoreCase))
                        diagnostics.Add(new("E_SIM_TIMER_OUTPUT_PIN", $"{source.Kind} output connection must use Q; found '{sourcePin}'.", path));
                }

                if (source.Role == ExecRole.CounterUp
                    && !string.Equals(connection.SourcePortId, "Q", StringComparison.OrdinalIgnoreCase))
                {
                    string sourcePin = connection.SourcePortId ?? string.Empty;
                    diagnostics.Add(sourcePin.Equals("CV", StringComparison.OrdinalIgnoreCase)
                        ? new("E_SIM_CTU_CV_UNSUPPORTED", "Numeric CTU CV wiring is not supported by the Boolean simulator; use Q only.", path)
                        : new("E_SIM_CTU_OUTPUT_PIN", $"CTU output connection must use Q; found '{sourcePin}'.", path));
                }

                source.Succs.Add(target);
                target.Preds.Add(source);
            }

            foreach (var input in counterInputConnections)
            {
                if (input.Value > 1)
                    diagnostics.Add(new("E_SIM_CTU_INPUT_FANIN", $"CTU {input.Key.Pin} accepts at most one incoming connection.", $"networks[{network.Id}].nodes[{input.Key.Node.Id}]"));
            }
            foreach (var counter in nodes.Where(node => node.Role == ExecRole.CounterUp))
            {
                if (counter.CounterCuInputs.Count != 1)
                    diagnostics.Add(new("E_SIM_CTU_CU_REQUIRED", "CTU requires exactly one CU input connection.", $"networks[{network.Id}].nodes[{counter.Id}].ports.CU"));
                if (counter.CounterResetInputs.Count > 1)
                    diagnostics.Add(new("E_SIM_CTU_INPUT_FANIN", "CTU R accepts at most one incoming connection.", $"networks[{network.Id}].nodes[{counter.Id}].ports.R"));
            }

            foreach (var timer in nodes.Where(node => node.Role is ExecRole.TimerOff or ExecRole.TimerPulse))
            {
                int inputCount = timerInputConnections.GetValueOrDefault(timer);
                if (inputCount == 0)
                    diagnostics.Add(new("E_SIM_TIMER_INPUT_REQUIRED", $"{timer.Kind} requires exactly one IN connection.", $"networks[{network.Id}].nodes[{timer.Id}].ports.IN"));
                else if (inputCount > 1)
                    diagnostics.Add(new("E_SIM_TIMER_INPUT_FANIN", $"{timer.Kind} accepts at most one IN connection.", $"networks[{network.Id}].nodes[{timer.Id}].ports.IN"));
            }

            if (!nodes.Any(x => x.Role == ExecRole.Rail))
                diagnostics.Add(new("E_SIM_NO_POWER_RAIL", $"Network '{network.Id}' has no PowerRailLeft node; the Level 1 slice needs an explicit logic source.", $"networks[{network.Id}]"));
            if (!nodes.Any(x => x.Role is ExecRole.Coil or ExecRole.SetCoil or ExecRole.ResetCoil or ExecRole.TimerOn or ExecRole.TimerOff or ExecRole.TimerPulse or ExecRole.CounterUp))
                diagnostics.Add(new("W_SIM_NO_COILS", $"Network '{network.Id}' drives no coil; nothing is written to the image by it.", $"networks[{network.Id}]", DiagnosticSeverity.Warning));

            var ordered = TopologicalOrder(nodes, network.Id, diagnostics);
            if (ordered is not null) evalOrder.AddRange(ordered);
        }

        if (evalOrder.Count > 0 && !coilVariables.Any())
            diagnostics.Add(new("W_SIM_NO_COILS", "The program drives no coil; a scan produces no image writes.", "program", DiagnosticSeverity.Warning));

        return new CompiledLadderProgram(diagnostics, evalOrder, contactVariables, coilVariables);
    }

    /// <summary>
    /// Evaluates one scan: every node in graph order computes its energization from predecessor
    /// states and applies its documented effect to the shared Boolean image.
    /// </summary>
    public void EvaluateScan(Dictionary<string, bool> store, int timeMs)
    {
        foreach (var node in EvalOrder)
        {
            bool energized = false;
            foreach (var pred in node.Preds)
            {
                if (pred.State) { energized = true; break; }
            }

            switch (node.Role)
            {
                case ExecRole.Rail:
                    node.State = true;
                    break;
                case ExecRole.ContactNo:
                    node.State = energized && OperandValue(store, node);
                    break;
                case ExecRole.ContactNc:
                    node.State = energized && !OperandValue(store, node);
                    break;
                case ExecRole.Coil:
                    node.State = energized;
                    if (node.Variable is not null) store[node.Variable] = energized;
                    break;
                case ExecRole.SetCoil:
                    node.State = energized;
                    if (energized && node.Variable is not null) store[node.Variable] = true;
                    break;
                case ExecRole.ResetCoil:
                    node.State = energized;
                    if (energized && node.Variable is not null) store[node.Variable] = false;
                    break;
                case ExecRole.TimerOn:
                    if (energized)
                    {
                        node.TimerStartedAtMs ??= timeMs;
                        node.State = (long)timeMs - node.TimerStartedAtMs.Value >= node.PresetMs;
                    }
                    else
                    {
                        node.TimerStartedAtMs = null;
                        node.State = false;
                    }
                    if (node.Variable is not null) store[node.Variable] = node.State;
                    break;
                case ExecRole.TimerOff:
                    if (energized)
                    {
                        node.TimerStartedAtMs = null;
                        node.State = true;
                    }
                    else if (node.State || node.TimerStartedAtMs.HasValue)
                    {
                        node.TimerStartedAtMs ??= timeMs;
                        node.State = (long)timeMs - node.TimerStartedAtMs.Value < node.PresetMs;
                    }
                    else
                    {
                        node.State = false;
                    }
                    if (node.Variable is not null) store[node.Variable] = node.State;
                    break;
                case ExecRole.TimerPulse:
                    bool pulseActive = node.TimerStartedAtMs is int activeStart
                        && (long)timeMs - activeStart < node.PresetMs;
                    if (energized && !node.TimerPreviousInput && !pulseActive)
                        node.TimerStartedAtMs = timeMs;
                    node.TimerPreviousInput = energized;
                    node.State = node.TimerStartedAtMs is int pulseStart
                        && (long)timeMs - pulseStart < node.PresetMs;
                    if (node.Variable is not null) store[node.Variable] = node.State;
                    break;
                case ExecRole.CounterUp:
                    bool reset = node.CounterResetInputs.Any(input => input.State);
                    bool countInput = node.CounterCuInputs.Any(input => input.State);
                    if (reset)
                    {
                        node.CounterValue = 0;
                    }
                    else if (countInput && !node.CounterPreviousCu && node.CounterValue < node.CounterPreset)
                    {
                        node.CounterValue++;
                    }
                    node.CounterPreviousCu = countInput;
                    node.State = node.CounterValue >= node.CounterPreset;
                    if (node.Variable is not null) store[node.Variable] = node.State;
                    break;
                default: // Conductor: PowerRailRight, Branch, BranchJoin, RungComment
                    node.State = energized;
                    break;
            }
        }
    }

    private static bool OperandValue(Dictionary<string, bool> store, ExecNode node)
        => node.Variable is not null && store.TryGetValue(node.Variable, out var value) && value;

    private static ExecRole? MapRole(LadderElementKind kind) => kind switch
    {
        LadderElementKind.PowerRailLeft => ExecRole.Rail,
        LadderElementKind.PowerRailRight => ExecRole.Conductor,
        LadderElementKind.Branch => ExecRole.Conductor,
        LadderElementKind.BranchJoin => ExecRole.Conductor,
        LadderElementKind.RungComment => ExecRole.Conductor,
        LadderElementKind.NormallyOpenContact => ExecRole.ContactNo,
        LadderElementKind.NormallyClosedContact => ExecRole.ContactNc,
        LadderElementKind.OutputCoil => ExecRole.Coil,
        LadderElementKind.SetCoil => ExecRole.SetCoil,
        LadderElementKind.ResetCoil => ExecRole.ResetCoil,
        LadderElementKind.TimerOn => ExecRole.TimerOn,
        LadderElementKind.TimerOff => ExecRole.TimerOff,
        LadderElementKind.TimerPulse => ExecRole.TimerPulse,
        LadderElementKind.CounterUp => ExecRole.CounterUp,
        _ => null
    };

    private static bool RequiresOperand(LadderElementKind kind) => kind
        is LadderElementKind.NormallyOpenContact or LadderElementKind.NormallyClosedContact
        or LadderElementKind.OutputCoil or LadderElementKind.SetCoil or LadderElementKind.ResetCoil
        or LadderElementKind.TimerOn or LadderElementKind.TimerOff or LadderElementKind.TimerPulse
        or LadderElementKind.CounterUp;

    private static int? ReadCtuPreset(LadderNode node, string path, ICollection<EngineeringDiagnostic> diagnostics)
    {
        var parameters = node.Parameters;
        string? rawPreset = null;
        int matchingKeys = 0;
        if (parameters is not null)
        {
            foreach (var parameter in parameters)
            {
                if (string.Equals(parameter.Key, "PV", StringComparison.OrdinalIgnoreCase))
                {
                    rawPreset = parameter.Value;
                    matchingKeys++;
                }
                else
                {
                    diagnostics.Add(new("E_SIM_CTU_PARAMETER", $"CTU parameter '{parameter.Key}' is unsupported; use only PV.", $"{path}.parameters[{parameter.Key}]"));
                }
            }
        }

        if (matchingKeys != 1
            || !int.TryParse(rawPreset, NumberStyles.None, CultureInfo.InvariantCulture, out int preset)
            || preset < 0)
        {
            diagnostics.Add(new("E_SIM_CTU_PRESET", "CTU requires exactly one non-negative integer parameters.PV value.", $"{path}.parameters.PV"));
            return null;
        }

        return preset;
    }

    private static void ValidateCtuPorts(LadderNode node, string path, ICollection<EngineeringDiagnostic> diagnostics)
    {
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CU"] = "in",
            ["R"] = "in",
            ["Q"] = "out",
            ["CV"] = "out"
        };
        if (node.Ports is null || node.Ports.Count != expected.Count)
        {
            diagnostics.Add(new("E_SIM_CTU_PORTS", "CTU must declare exactly the CU/R input and Q/CV output ports.", $"{path}.ports"));
            return;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var port in node.Ports)
        {
            if (port is null || string.IsNullOrWhiteSpace(port.Id) || !expected.TryGetValue(port.Id, out var direction) || !seen.Add(port.Id))
            {
                diagnostics.Add(new("E_SIM_CTU_PORTS", "CTU ports must declare CU, R, Q, and CV exactly once.", $"{path}.ports"));
                continue;
            }

            if (!string.Equals(port.Direction, direction, StringComparison.OrdinalIgnoreCase))
                diagnostics.Add(new("E_SIM_CTU_PORT_DIRECTION", $"CTU port '{port.Id}' must have direction '{direction}'.", $"{path}.ports[{port.Id}].direction"));
        }

        if (seen.Count != expected.Count)
            diagnostics.Add(new("E_SIM_CTU_PORTS", "CTU ports must declare CU, R, Q, and CV exactly once.", $"{path}.ports"));
    }

    private static int? ReadTimerPreset(
        LadderNode node,
        string path,
        LadderElementKind timerKind,
        ICollection<EngineeringDiagnostic> diagnostics)
    {
        string timerName = timerKind switch
        {
            LadderElementKind.TimerOn => "TON",
            LadderElementKind.TimerOff => "TOF",
            LadderElementKind.TimerPulse => "TP",
            _ => timerKind.ToString()
        };
        var parameters = node.Parameters;
        if (parameters is null)
        {
            diagnostics.Add(new("E_SIM_TIMER_PRESET", $"{timerName} parameters must include a non-negative integer presetMs value.", path));
            return null;
        }

        string? rawPreset = null;
        int matchingKeys = 0;
        foreach (var parameter in parameters)
        {
            if (string.Equals(parameter.Key, "presetMs", StringComparison.OrdinalIgnoreCase))
            {
                rawPreset = parameter.Value;
                matchingKeys++;
            }
            else
            {
                diagnostics.Add(new("E_SIM_TIMER_PARAMETER", $"{timerName} parameter '{parameter.Key}' is not supported; use only presetMs.", $"{path}.parameters[{parameter.Key}]"));
            }
        }

        if (matchingKeys != 1
            || !int.TryParse(rawPreset, NumberStyles.None, CultureInfo.InvariantCulture, out int presetMs)
            || presetMs < 0)
        {
            diagnostics.Add(new("E_SIM_TIMER_PRESET", $"{timerName} requires exactly one non-negative integer presetMs parameter.", $"{path}.parameters.presetMs"));
            return null;
        }

        return presetMs;
    }

    private static void ValidateBooleanTimerPorts(LadderNode node, string path, ICollection<EngineeringDiagnostic> diagnostics)
    {
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["IN"] = "in",
            ["Q"] = "out"
        };
        if (node.Ports is null || node.Ports.Count != expected.Count)
        {
            diagnostics.Add(new("E_SIM_TIMER_PORTS", $"{node.Kind} must declare exactly the Boolean IN input and Q output ports; elapsed-time ports are unsupported.", $"{path}.ports"));
            return;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var port in node.Ports)
        {
            if (port is null || string.IsNullOrWhiteSpace(port.Id) || !expected.TryGetValue(port.Id, out var direction) || !seen.Add(port.Id))
            {
                diagnostics.Add(new("E_SIM_TIMER_PORTS", $"{node.Kind} ports must declare IN and Q exactly once.", $"{path}.ports"));
                continue;
            }

            if (!string.Equals(port.Direction, direction, StringComparison.OrdinalIgnoreCase))
                diagnostics.Add(new("E_SIM_TIMER_PORT_DIRECTION", $"{node.Kind} port '{port.Id}' must have direction '{direction}'.", $"{path}.ports[{port.Id}].direction"));
        }

        if (seen.Count != expected.Count)
            diagnostics.Add(new("E_SIM_TIMER_PORTS", $"{node.Kind} ports must declare IN and Q exactly once.", $"{path}.ports"));
    }

    /// <summary>
    /// IEC timer convention: ET/PT/CV carry numeric elapsed-time, preset, or count values. Wiring one
    /// into or out of a Boolean slice block would silently execute a number as a Bool, so the pin is
    /// rejected outright instead of approximated.
    /// </summary>
    private static bool IsNumericTimerPin(string pin) =>
        pin.Equals("ET", StringComparison.OrdinalIgnoreCase)
        || pin.Equals("PT", StringComparison.OrdinalIgnoreCase)
        || pin.Equals("CV", StringComparison.OrdinalIgnoreCase);

    private static string NumericTimerPinMessage(string pin) =>
        $"Numeric TON pin '{pin}' is not supported by the Boolean simulator; it would run an elapsed-time value as a Bool. Wire IN and Q only.";

    /// <summary>
    /// Kahn topological order with ties broken by IR node order, so the same IR always yields
    /// the same scan execution order. Returns <c>null</c> (and reports <c>E_SIM_CYCLE</c>) when
    /// the wire graph contains a cycle.
    /// </summary>
    private static List<ExecNode>? TopologicalOrder(List<ExecNode> nodes, string networkId, List<EngineeringDiagnostic> diagnostics)
    {
        var indegree = nodes.ToDictionary(x => x, x => x.Preds.Count);
        var ready = new PriorityQueue<ExecNode, int>();
        foreach (var node in nodes)
            if (indegree[node] == 0) ready.Enqueue(node, node.Order);

        var ordered = new List<ExecNode>(nodes.Count);
        while (ready.TryDequeue(out var node, out _))
        {
            ordered.Add(node);
            foreach (var succ in node.Succs)
            {
                indegree[succ]--;
                if (indegree[succ] == 0) ready.Enqueue(succ, succ.Order);
            }
        }

        if (ordered.Count == nodes.Count) return ordered;

        var stuck = nodes.Except(ordered).Select(x => x.Id).OrderBy(x => x, StringComparer.Ordinal);
        diagnostics.Add(new("E_SIM_CYCLE",
            $"Network '{networkId}' contains a wire cycle among nodes [{string.Join(", ", stuck)}]; the Level 1 slice rejects feedback connections instead of guessing a fixpoint.",
            $"networks[{networkId}]"));
        return null;
    }
}
