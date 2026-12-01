using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Ladder.Validation;

/// <summary>
/// Tuning for <see cref="LadderValidator"/>. The defaults enable every check (strict CI gate); each rule can be
/// switched off while a diagram is still being sketched.
/// </summary>
public sealed record LadderValidatorOptions
{
    /// <summary>All checks enabled.</summary>
    public static LadderValidatorOptions Default { get; } = new();

    /// <summary>Report <see cref="LadderValidator.DanglingOutPort"/> when an element that owns an Out port feeds nothing.</summary>
    public bool RequireOutgoingConnection { get; init; } = true;

    /// <summary>Report <see cref="LadderValidator.AlwaysOnRung"/> when a terminal is wired straight onto the left power rail.</summary>
    public bool ReportAlwaysOnRungs { get; init; } = true;

    /// <summary>Report <see cref="LadderValidator.DuplicateCoilAcrossNetworks"/> when one non-latching coil variable is assigned in several networks.</summary>
    public bool ReportDuplicateCoilsAcrossNetworks { get; init; } = true;

    /// <summary>Report <see cref="LadderValidator.UndeclaredInstance"/> when <c>{Name}.{Arm}</c> addresses a timer/counter arm no instance in the program declares.</summary>
    public bool ReportUnknownInstanceArms { get; init; } = true;
}

/// <summary>
/// Static structural validator for <see cref="LadderProgram"/>. It inspects the graph only — it never simulates,
/// never touches a vendor IDE and never mutates the program — and returns <see cref="LadderDiagnostic"/> findings
/// in a deterministic order (networks top to bottom, elements in declaration order, connections in declaration order),
/// followed by the program-wide checks.
/// <para>Diagnostic codes. This stage owns the LDR-1xx family; LDR-0xx is IR parsing and LDR-2xx belongs to
/// <see cref="LadderConditionGraph"/> (LDR-210 unfed terminal, LDR-211 no conducting path, LDR-212 path truncation).</para>
/// <code>
/// code    severity  rule
/// LDR-101 Error     Element owns an In port but no connection feeds it (dangling input / floating rung).
/// LDR-102 Error     Element owns an Out port but feeds nothing (dangling output / dead branch end).
/// LDR-103 Error     Connection endpoint names an element that the network does not declare.
/// LDR-104 Error     Connection uses a port the element does not own, or wires something other than Out to In.
/// LDR-105 Warning   The same From.FromPort -> To.ToPort edge is listed more than once.
/// LDR-106 Warning   Connection whose From and To are the same element (self loop).
/// LDR-110 Warning   Two coils in one network write the same address (last rung wins).
/// LDR-111 Warning   The same non-latching coil variable is assigned in more than one network.
/// LDR-120 Warning   The left power rail is wired directly to the right power rail (rail-to-rail short).
/// LDR-121 Warning   A terminal is wired straight onto the left power rail, so its rung is always on.
/// LDR-130 Error     Timer/counter without an instance name, so the schema arms (Q, ET, CV, QU, QD) are unaddressable.
/// LDR-131 Error     Timer/counter without a preset value (PV).
/// LDR-132 Error     Instance arm is not declared for that kind by LadderIrSchema.InstanceMembers (TON.CV, CTU.ET, ...).
/// LDR-133 Warning   Reference to a timer/counter arm of an instance the program never declares.
/// LDR-134 Warning   Two timer/counter elements share one instance name (arms resolve ambiguously).
/// LDR-140 Error     Fork whose alternative reaches neither a terminal element nor a power rail (branch without exit).
/// LDR-141 Error     Directed cycle in the power flow; the rung never converges (steady-state flow is undefined).
/// LDR-150 Error     Network must declare exactly one left rail and exactly one right rail.
/// LDR-151 Error     Element id declared more than once inside one network.
/// LDR-152 Warning   No well-formed connection leaves the left power rail; nothing in the network is powered.
/// </code>
/// <para>Structural findings that a vendored compiler would own (data types, address ranges, instruction
/// support) are deliberately out of scope: backends report those as <c>BD-&lt;VENDOR&gt;-xxx</c>.</para>
/// </summary>
public sealed class LadderValidator
{
    // ---- LDR-1xx diagnostic codes (stable, machine readable) ---------------------------------

    /// <summary>Element owns an In port but no connection feeds it.</summary>
    public const string DanglingInPort = "LDR-101";

    /// <summary>Element owns an Out port but feeds nothing.</summary>
    public const string DanglingOutPort = "LDR-102";

    /// <summary>Connection endpoint names an element the network does not declare.</summary>
    public const string UnknownConnectionEndpoint = "LDR-103";

    /// <summary>Connection uses a port the element does not own, or wires something other than Out to In.</summary>
    public const string ConnectionPortMismatch = "LDR-104";

    /// <summary>The same connection edge is listed more than once.</summary>
    public const string DuplicateConnection = "LDR-105";

    /// <summary>Connection whose From and To are the same element.</summary>
    public const string SelfLoopConnection = "LDR-106";

    /// <summary>Two coils in one network write the same address.</summary>
    public const string DuplicateCoil = "LDR-110";

    /// <summary>The same non-latching coil variable is assigned in more than one network.</summary>
    public const string DuplicateCoilAcrossNetworks = "LDR-111";

    /// <summary>Left power rail wired directly to the right power rail.</summary>
    public const string RailShortCircuit = "LDR-120";

    /// <summary>Terminal wired straight onto the left power rail (always on).</summary>
    public const string AlwaysOnRung = "LDR-121";

    /// <summary>Timer/counter without an instance name.</summary>
    public const string MissingInstanceName = "LDR-130";

    /// <summary>Timer/counter without a preset value.</summary>
    public const string MissingPreset = "LDR-131";

    /// <summary>Instance arm not declared for that kind by <see cref="LadderIrSchema.InstanceMembers"/>.</summary>
    public const string UnknownInstanceArm = "LDR-132";

    /// <summary>Reference to an arm of an instance the program never declares.</summary>
    public const string UndeclaredInstance = "LDR-133";

    /// <summary>Two timer/counter elements share one instance name.</summary>
    public const string DuplicateInstanceName = "LDR-134";

    /// <summary>Fork whose alternative reaches neither a terminal nor a rail.</summary>
    public const string BranchWithoutExit = "LDR-140";

    /// <summary>Directed cycle in the power flow.</summary>
    public const string PowerFlowCycle = "LDR-141";

    /// <summary>Missing or duplicated power rail.</summary>
    public const string RailLayout = "LDR-150";

    /// <summary>Element id declared more than once inside one network.</summary>
    public const string DuplicateElementId = "LDR-151";

    /// <summary>No connection leaves the left power rail.</summary>
    public const string UnpoweredNetwork = "LDR-152";

    /// <summary>Every code this validator can emit, in numeric order.</summary>
    public static readonly IReadOnlyList<string> Codes =
    [
        DanglingInPort, DanglingOutPort, UnknownConnectionEndpoint, ConnectionPortMismatch, DuplicateConnection,
        SelfLoopConnection, DuplicateCoil, DuplicateCoilAcrossNetworks, RailShortCircuit, AlwaysOnRung,
        MissingInstanceName, MissingPreset, UnknownInstanceArm, UndeclaredInstance, DuplicateInstanceName,
        BranchWithoutExit, PowerFlowCycle, RailLayout, DuplicateElementId, UnpoweredNetwork
    ];

    /// <summary>Union of every arm name declared by <see cref="LadderIrSchema.InstanceMembers"/> (Q, ET, CV, QU, QD).</summary>
    private static readonly HashSet<string> AllArmNames =
        LadderIrSchema.InstanceMembers.Values.SelectMany(v => v).ToHashSet(StringComparer.Ordinal);

    private readonly LadderValidatorOptions _options;

    /// <summary>Validator with <see cref="LadderValidatorOptions.Default"/>.</summary>
    public LadderValidator() : this(LadderValidatorOptions.Default)
    {
    }

    public LadderValidator(LadderValidatorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>
    /// Validates every network of <paramref name="program"/> and the program-wide instance/coil tables.
    /// Returns an empty list for a structurally sound program; ordering is deterministic but not sorted by code.
    /// </summary>
    public IReadOnlyList<LadderDiagnostic> Validate(LadderProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);

        var diagnostics = new List<LadderDiagnostic>();
        foreach (var network in program.Networks)
            ValidateNetwork(network, diagnostics);

        var instances = ValidateInstances(program, diagnostics);
        ValidateInstanceArms(program, instances, diagnostics);

        if (_options.ReportDuplicateCoilsAcrossNetworks)
            ValidateCrossNetworkCoils(program, diagnostics);

        return diagnostics;
    }

    /// <summary>The instance name of a timer/counter element; null for every other kind.</summary>
    public static string? InstanceOf(LadderElement element) => element switch
    {
        TimerOn t => t.Instance,
        TimerOff t => t.Instance,
        TimerPulse t => t.Instance,
        CounterUp c => c.Instance,
        CounterDown c => c.Instance,
        CounterUpDown c => c.Instance,
        _ => null
    };

    /// <summary>The preset text of a timer/counter element; null for every other kind.</summary>
    public static string? PresetOf(LadderElement element) => element switch
    {
        TimerOn t => t.Preset,
        TimerOff t => t.Preset,
        TimerPulse t => t.Preset,
        CounterUp c => c.Preset,
        CounterDown c => c.Preset,
        CounterUpDown c => c.Preset,
        _ => null
    };

    /// <summary>True for the four coil kinds (the elements that drive a variable from the rung condition).</summary>
    public static bool IsCoil(LadderElement element) => element is OutputCoil or SetCoil or ResetCoil or NegatedCoil;

    /// <summary>
    /// Address written by a coil element; null when the element is not a coil or carries no variable.
    /// Composite names such as <c>T1.Q</c> are returned unchanged.
    /// </summary>
    public static string? CoilAddressOf(LadderElement element)
        => IsCoil(element) && !string.IsNullOrWhiteSpace(element.Variable) ? element.Variable : null;

    /// <summary>Every variable-shaped string an element reads or writes (contacts, operands, targets, FB arguments, presets).</summary>
    public static IReadOnlyList<string> ReferencedVariables(LadderElement element)
    {
        var result = new List<string>();
        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) result.Add(value.Trim());
        }

        Add(element.Variable);
        switch (element)
        {
            case Compare c:
                Add(c.OperandA);
                Add(c.OperandB);
                break;
            case Move m:
                Add(m.Source);
                Add(m.Target);
                break;
            case Arithmetic a:
                Add(a.OperandA);
                Add(a.OperandB);
                Add(a.Target);
                break;
            case CounterUp c:
                Add(c.Reset);
                break;
            case CounterDown c:
                Add(c.Load);
                break;
            case CounterUpDown c:
                Add(c.CountDown);
                Add(c.Reset);
                Add(c.Load);
                break;
            case FunctionBlockCall fb:
                foreach (var value in fb.Arguments.Values) Add(value);
                break;
            case VendorInstruction vi:
                foreach (var value in vi.Operands) Add(value);
                break;
            case TimerOn t:
                Add(t.Preset);
                break;
            case TimerOff t:
                Add(t.Preset);
                break;
            case TimerPulse t:
                Add(t.Preset);
                break;
        }

        return result;
    }

    // ---- per network --------------------------------------------------------------------------

    private void ValidateNetwork(LadderNetwork network, List<LadderDiagnostic> diagnostics)
    {
        var byId = new Dictionary<string, LadderElement>(StringComparer.Ordinal);
        foreach (var element in network.Elements)
        {
            if (!byId.TryAdd(element.Id, element))
            {
                diagnostics.Add(Error(DuplicateElementId, network,
                    $"Element id '{element.Id}' is declared more than once in network '{network.Id}'.", element.Id));
            }
        }

        var leftRails = network.Elements.Count(e => e is PowerRailLeft);
        if (leftRails != 1)
        {
            diagnostics.Add(Error(RailLayout, network,
                $"Network '{network.Id}' must declare exactly one left power rail ('{LadderNetwork.LeftRailId}'), found {leftRails}."));
        }

        var rightRails = network.Elements.Count(e => e is PowerRailRight);
        if (rightRails != 1)
        {
            diagnostics.Add(Error(RailLayout, network,
                $"Network '{network.Id}' must declare exactly one right power rail ('{LadderNetwork.RightRailId}'), found {rightRails}."));
        }

        // Adjacency keeps only well-formed Out -> In edges between declared elements, de-duplicated, self loops excluded.
        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var fedInputs = new HashSet<string>(StringComparer.Ordinal);
        var seenEdges = new HashSet<string>(StringComparer.Ordinal);

        foreach (var connection in network.Connections)
        {
            var edge = $"{connection.FromElementId}\u001f{connection.FromPort}\u001f{connection.ToElementId}\u001f{connection.ToPort}";
            if (!seenEdges.Add(edge))
            {
                diagnostics.Add(Warning(DuplicateConnection, network,
                    $"Connection {Describe(connection)} is listed more than once in network '{network.Id}'.",
                    connection.FromElementId));
            }

            var fromKnown = byId.TryGetValue(connection.FromElementId, out var from);
            var toKnown = byId.TryGetValue(connection.ToElementId, out var to);

            if (!fromKnown)
            {
                diagnostics.Add(Error(UnknownConnectionEndpoint, network,
                    $"Connection {Describe(connection)} starts at '{connection.FromElementId}', which network '{network.Id}' does not declare.",
                    connection.ToElementId));
            }

            if (!toKnown)
            {
                diagnostics.Add(Error(UnknownConnectionEndpoint, network,
                    $"Connection {Describe(connection)} ends at '{connection.ToElementId}', which network '{network.Id}' does not declare.",
                    connection.FromElementId));
            }

            if (fromKnown && !LadderIrSchema.HasOutPort(from!))
            {
                diagnostics.Add(Error(ConnectionPortMismatch, network,
                    $"Element '{from!.Id}' ({LadderIrSchema.KindOf(from)}) has no Out port, but connection {Describe(connection)} leaves it from '{connection.FromPort}'.",
                    from.Id));
            }
            else if (fromKnown && connection.FromPort != LadderElement.OutPort)
            {
                diagnostics.Add(Error(ConnectionPortMismatch, network,
                    $"Connection {Describe(connection)} leaves element '{connection.FromElementId}' from port '{connection.FromPort}'; only '{LadderElement.OutPort}' can be a source port.",
                    connection.FromElementId));
            }

            if (toKnown && !LadderIrSchema.HasInPort(to!))
            {
                diagnostics.Add(Error(ConnectionPortMismatch, network,
                    $"Element '{to!.Id}' ({LadderIrSchema.KindOf(to)}) has no In port, but connection {Describe(connection)} enters it at '{connection.ToPort}'.",
                    to.Id));
            }
            else if (toKnown && connection.ToPort != LadderElement.InPort)
            {
                diagnostics.Add(Error(ConnectionPortMismatch, network,
                    $"Connection {Describe(connection)} enters element '{connection.ToElementId}' at port '{connection.ToPort}'; only '{LadderElement.InPort}' can be a target port.",
                    connection.ToElementId));
            }

            if (string.Equals(connection.FromElementId, connection.ToElementId, StringComparison.Ordinal))
            {
                diagnostics.Add(Warning(SelfLoopConnection, network,
                    $"Connection {Describe(connection)} wires element '{connection.FromElementId}' onto itself.",
                    connection.FromElementId));
                continue;
            }

            var wellFormed = fromKnown && toKnown
                                           && connection.FromPort == LadderElement.OutPort
                                           && connection.ToPort == LadderElement.InPort
                                           && LadderIrSchema.HasOutPort(from!)
                                           && LadderIrSchema.HasInPort(to!);
            if (!wellFormed) continue;

            fedInputs.Add(connection.ToElementId);
            if (!adjacency.TryGetValue(connection.FromElementId, out var targets))
                adjacency[connection.FromElementId] = targets = [];
            if (!targets.Contains(connection.ToElementId, StringComparer.Ordinal))
                targets.Add(connection.ToElementId);
        }

        // 1. Dangling ports.
        foreach (var element in network.Elements)
        {
            var needsInput = LadderIrSchema.HasInPort(element) && element is not PowerRailRight;
            if (needsInput && !fedInputs.Contains(element.Id))
            {
                diagnostics.Add(Error(DanglingInPort, network,
                    $"Element '{element.Id}' ({LadderIrSchema.KindOf(element)}) has no incoming connection on its '{LadderElement.InPort}' port; the rung is floating.",
                    element.Id));
            }

            var needsOutput = LadderIrSchema.HasOutPort(element) && element is not PowerRailLeft;
            if (needsOutput && _options.RequireOutgoingConnection && !adjacency.ContainsKey(element.Id))
            {
                diagnostics.Add(Error(DanglingOutPort, network,
                    $"Element '{element.Id}' ({LadderIrSchema.KindOf(element)}) has no outgoing connection from its '{LadderElement.OutPort}' port; the branch is a dead end.",
                    element.Id));
            }
        }

        // 2. Rail-to-rail short and always-on rungs.
        foreach (var connection in network.Connections)
        {
            var fromLeftRail = string.Equals(connection.FromElementId, LadderNetwork.LeftRailId, StringComparison.Ordinal);
            if (!fromLeftRail || connection.FromPort != LadderElement.OutPort || connection.ToPort != LadderElement.InPort) continue;

            if (string.Equals(connection.ToElementId, LadderNetwork.RightRailId, StringComparison.Ordinal))
            {
                diagnostics.Add(Warning(RailShortCircuit, network,
                    $"Network '{network.Id}' wires the left power rail ({LadderNetwork.LeftRailId}) straight onto the right power rail ({LadderNetwork.RightRailId}); the rung is an unconditional short.",
                    connection.ToElementId));
                continue;
            }

            if (_options.ReportAlwaysOnRungs
                && byId.TryGetValue(connection.ToElementId, out var terminal)
                && terminal is not PowerRailRight
                && LadderIrSchema.IsTerminal(terminal))
            {
                diagnostics.Add(Warning(AlwaysOnRung, network,
                    $"Terminal '{terminal.Id}' ({LadderIrSchema.KindOf(terminal)}) is fed directly from the left power rail with no condition; it is always on.",
                    terminal.Id));
            }
        }

        // 3. Duplicate coil addresses inside one network.
        foreach (var group in network.Elements
                     .Where(e => CoilAddressOf(e) != null)
                     .GroupBy(e => CoilAddressOf(e)!, StringComparer.Ordinal)
                     .Where(g => g.Count() > 1))
        {
            var ids = string.Join(", ", group.Select(e => e.Id));
            var first = group.Skip(1).First();
            diagnostics.Add(Warning(DuplicateCoil, network,
                $"Coil address '{group.Key}' is written by {group.Count()} coils in network '{network.Id}' ({ids}); the last rung wins and the others are dead logic.",
                first.Id));
        }

        // 4. Branch topology.
        var sinks = network.Elements.Where(LadderIrSchema.IsTerminal).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var element in network.Elements)
        {
            if (!adjacency.TryGetValue(element.Id, out var alternatives) || alternatives.Count < 2) continue;
            foreach (var alternative in alternatives)
            {
                if (CanReachSink(alternative, adjacency, sinks)) continue;
                diagnostics.Add(Error(BranchWithoutExit, network,
                    $"Branch from '{element.Id}' has no exit: alternative '{alternative}' reaches neither a terminal element nor a power rail.",
                    element.Id));
            }
        }

        var cycle = FindFirstCycle(network.Elements.Select(e => e.Id).ToList(), adjacency);
        if (cycle is not null)
        {
            diagnostics.Add(Error(PowerFlowCycle, network,
                $"Power flow never converges: cycle {string.Join(" -> ", cycle)}.",
                cycle[0]));
        }

        // 5. Network must actually be powered from the left rail.
        if (!adjacency.ContainsKey(LadderNetwork.LeftRailId))
        {
            diagnostics.Add(Warning(UnpoweredNetwork, network,
                $"No connection leaves the left power rail ('{LadderNetwork.LeftRailId}') in network '{network.Id}'; nothing in it is powered."));
        }
    }

    // ---- program-wide --------------------------------------------------------------------------

    /// <summary>Validates instance names/presets and returns instance name → element kind of every timer/counter.</summary>
    private static Dictionary<string, string> ValidateInstances(LadderProgram program, List<LadderDiagnostic> diagnostics)
    {
        var instances = new Dictionary<string, string>(StringComparer.Ordinal);
        var declaredBy = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var network in program.Networks)
        {
            foreach (var element in network.Elements)
            {
                var kind = LadderIrSchema.KindOf(element);
                if (!LadderIrSchema.InstanceMembers.TryGetValue(kind, out var arms)) continue;

                var instance = InstanceOf(element);
                var preset = PresetOf(element);

                if (string.IsNullOrWhiteSpace(instance))
                {
                    diagnostics.Add(Error(MissingInstanceName, network,
                        $"Element '{element.Id}' ({kind}) has no instance name, so its schema arms ({string.Join(", ", arms)}) cannot be addressed from other rungs.",
                        element.Id));
                }
                else if (declaredBy.TryGetValue(instance, out var owner))
                {
                    diagnostics.Add(Warning(DuplicateInstanceName, network,
                        $"Instance name '{instance}' is used by both '{owner}' and '{element.Id}'; arm references resolve ambiguously.",
                        element.Id));
                }
                else
                {
                    declaredBy[instance] = element.Id;
                    instances[instance] = kind;
                }

                if (string.IsNullOrWhiteSpace(preset))
                {
                    diagnostics.Add(Error(MissingPreset, network,
                        $"Element '{element.Id}' ({kind}) has no preset value, so the elapsed/count comparison can never be reached.",
                        element.Id));
                }
            }
        }

        return instances;
    }

    /// <summary>Checks <c>{Instance}.{Arm}</c> references against <see cref="LadderIrSchema.InstanceMembers"/>.</summary>
    private void ValidateInstanceArms(LadderProgram program, Dictionary<string, string> instances, List<LadderDiagnostic> diagnostics)
    {
        if (instances.Count == 0 && !_options.ReportUnknownInstanceArms) return;

        foreach (var network in program.Networks)
        {
            foreach (var element in network.Elements)
            {
                foreach (var reference in ReferencedVariables(element))
                {
                    if (reference.Count(ch => ch == '.') != 1) continue;
                    var dot = reference.IndexOf('.');
                    var prefix = reference[..dot];
                    var arm = reference[(dot + 1)..];
                    if (prefix.Length == 0 || arm.Length == 0) continue;

                    if (instances.TryGetValue(prefix, out var kind))
                    {
                        var arms = LadderIrSchema.InstanceMembers[kind];
                        if (arms.Contains(arm, StringComparer.Ordinal)) continue;
                        diagnostics.Add(Error(UnknownInstanceArm, network,
                            $"Reference '{reference}' on element '{element.Id}': '{arm}' is not an arm of {kind} (a {kind} instance '{prefix}' exposes {string.Join(", ", arms)}).",
                            element.Id));
                    }
                    else if (_options.ReportUnknownInstanceArms && AllArmNames.Contains(arm))
                    {
                        diagnostics.Add(Warning(UndeclaredInstance, network,
                            $"Reference '{reference}' on element '{element.Id}' addresses a timer/counter arm, but no timer/counter instance named '{prefix}' is declared in program '{program.ProgramId}'.",
                            element.Id));
                    }
                }
            }
        }
    }

    private static void ValidateCrossNetworkCoils(LadderProgram program, List<LadderDiagnostic> diagnostics)
    {
        var firstNetworkByAddress = new Dictionary<string, string>(StringComparer.Ordinal);
        var reported = new HashSet<string>(StringComparer.Ordinal);

        foreach (var network in program.Networks)
        {
            foreach (var element in network.Elements)
            {
                // Only non-latching coils: Set/Reset coils are legitimately scattered over several rungs.
                if (element is not (OutputCoil or NegatedCoil)) continue;
                var address = CoilAddressOf(element);
                if (address is null) continue;

                if (!firstNetworkByAddress.TryGetValue(address, out var firstNetwork))
                {
                    firstNetworkByAddress[address] = network.Id;
                    continue;
                }

                if (string.Equals(firstNetwork, network.Id, StringComparison.Ordinal)) continue; // LDR-110 owns this case
                if (!reported.Add(address)) continue;

                diagnostics.Add(Warning(DuplicateCoilAcrossNetworks, network,
                    $"Coil address '{address}' is assigned in network '{firstNetwork}' and again in '{network.Id}'; the rung executed last wins.",
                    element.Id));
            }
        }
    }

    // ---- graph helpers -------------------------------------------------------------------------

    private static bool CanReachSink(string start, Dictionary<string, List<string>> adjacency, HashSet<string> sinks)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(start);
        while (pending.Count > 0)
        {
            var node = pending.Pop();
            if (!visited.Add(node)) continue;
            if (sinks.Contains(node)) return true;
            if (!adjacency.TryGetValue(node, out var targets)) continue;
            foreach (var target in targets) pending.Push(target);
        }

        return false;
    }

    /// <summary>Depth-first detection of the first directed cycle; the returned list starts and ends at the same element.</summary>
    private static List<string>? FindFirstCycle(IReadOnlyList<string> order, Dictionary<string, List<string>> adjacency)
    {
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 1 = on stack, 2 = finished
        var stack = new List<string>();

        List<string>? Visit(string node)
        {
            state[node] = 1;
            stack.Add(node);

            if (adjacency.TryGetValue(node, out var targets))
            {
                foreach (var next in targets)
                {
                    var seen = state.TryGetValue(next, out var value) ? value : 0;
                    if (seen == 0)
                    {
                        var found = Visit(next);
                        if (found is not null) return found;
                    }
                    else if (seen == 1)
                    {
                        var cycle = stack.Skip(stack.IndexOf(next)).ToList();
                        cycle.Add(next);
                        return cycle;
                    }
                }
            }

            stack.RemoveAt(stack.Count - 1);
            state[node] = 2;
            return null;
        }

        foreach (var id in order)
        {
            if (state.TryGetValue(id, out var seen) && seen != 0) continue;
            var cycle = Visit(id);
            if (cycle is not null) return cycle;
        }

        return null;
    }

    private static string Describe(LadderConnection connection)
        => $"{connection.FromElementId}.{connection.FromPort} -> {connection.ToElementId}.{connection.ToPort}";

    private static LadderDiagnostic Error(string code, LadderNetwork network, string message, string? elementId = null)
        => new(DiagnosticSeverity.Error, code, message, network.Id, elementId);

    private static LadderDiagnostic Warning(string code, LadderNetwork network, string message, string? elementId = null)
        => new(DiagnosticSeverity.Warning, code, message, network.Id, elementId);
}
