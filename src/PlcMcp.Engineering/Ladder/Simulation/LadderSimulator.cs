using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Ladder.Simulation;

/// <summary>
/// Level-1 offline ladder interpreter over the IR graph (see <see cref="ILadderSimulator"/>).
/// <para>Scan model, once per <see cref="StepScan"/>:</para>
/// <list type="number">
/// <item>Networks are evaluated top to bottom. Within one network the conducting subgraph (contacts and compares) is
/// resolved first — power is propagated from <see cref="LadderNetwork.LeftRailId"/> until the set of powered ports stops
/// growing, so series/parallel branches and seal-in loops are handled without relying on element order.</item>
/// <item>Terminals (coils, timers, counters, MOVE, arithmetic) then execute in element order, EN-style: they act only when
/// power reaches their In port. Coil writes are visible to the following networks of the same scan, never to contacts of
/// the network that produced them (that is what makes a seal-in rung latch on the next scan).</item>
/// <item>Timers advance by <see cref="ScanCycleMs"/> per scan; counters count FALSE→TRUE edges of their In power and of the
/// CD input; Reset and Load are level-sensitive. Edge memory is cleared by <see cref="Reset"/>.</item>
/// </list>
/// <para>
/// Unsupported constructs are reported, never executed: <see cref="FunctionBlockCall"/> and <see cref="VendorInstruction"/>
/// raise <see cref="LadderSimulationCodes.UnsupportedElement"/>, unknown names raise
/// <see cref="LadderSimulationCodes.UnknownVariable"/>. Diagnostics are per scan and de-duplicated within the scan.
/// </para>
/// <para>This is a functional model for requirement validation and test generation, not a timing-accurate PLC emulator:
/// <see cref="LadderScanResult.ElapsedMs"/> is simulated process time (ScanIndex × ScanCycleMs), never wall clock.</para>
/// </summary>
public sealed class LadderSimulator : ILadderSimulator
{
    private readonly LadderVariableIndex _index;
    private readonly Dictionary<string, LadderValue> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _contactEdgeMemory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _instanceInputMemory = new(StringComparer.Ordinal);
    private readonly List<(string Instance, string Owners)> _sharedInstances;
    private readonly IReadOnlyList<string> _inputs;
    private readonly IReadOnlyList<string> _outputs;
    private int _scanCount;

    /// <summary>
    /// Creates a simulator. <paramref name="variables"/> may be empty or partial: names the IR references are inferred
    /// from usage, so a program can be simulated before its variable table is complete.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="program"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="scanCycleMs"/> is not positive.</exception>
    public LadderSimulator(LadderProgram program, IReadOnlyList<VariableDefinition>? variables, int scanCycleMs)
    {
        Program = program ?? throw new ArgumentNullException(nameof(program));
        if (scanCycleMs <= 0) throw new ArgumentOutOfRangeException(nameof(scanCycleMs), scanCycleMs, "Scan cycle must be a positive number of milliseconds.");

        ScanCycleMs = scanCycleMs;
        _index = LadderVariableIndexBuilder.Build(program, variables);
        _sharedInstances = FindSharedInstances(program);
        _outputs = _index.WriteOrder.ToArray();
        _inputs = BuildInputs();
        Reset();
    }

    public LadderProgram Program { get; }

    public int ScanCycleMs { get; }

    public int ScanCount => _scanCount;

    public IReadOnlyList<string> Inputs => _inputs;

    public IReadOnlyList<string> Outputs => _outputs;

    public bool TrySetInput(string variable, string valueText)
    {
        if (!TryResolveWritable(variable, out var info)) return false;
        if (string.IsNullOrWhiteSpace(valueText)) return false;
        if (!LadderValue.TryParse(valueText, info.DataType, out var parsed) || parsed.IsUnknown) return false;
        _values[info.Name] = LadderValueOperations.Coerce(parsed, info.ValueKind);
        return true;
    }

    public bool TrySetInput(string variable, LadderValue value)
    {
        if (!TryResolveWritable(variable, out var info)) return false;
        if (value.IsUnknown) return false;
        _values[info.Name] = LadderValueOperations.Coerce(value, info.ValueKind);
        return true;
    }

    public LadderValue Read(string variable)
        => !string.IsNullOrWhiteSpace(variable) && _values.TryGetValue(variable, out var value) ? value : LadderValue.Unknown;

    public IReadOnlyDictionary<string, LadderValue> Snapshot()
    {
        var snapshot = new Dictionary<string, LadderValue>(_values.Count, StringComparer.Ordinal);
        // Ordered by the index, so the snapshot is stable; instance roots have no scalar value and are omitted
        // (read their members: T1.Q, T1.ET, C1.CV, …).
        foreach (var variable in _index.Ordered)
        {
            if (variable.IsInstanceRoot) continue;
            snapshot[variable.Name] = _values.TryGetValue(variable.Name, out var value) ? value : LadderValue.Unknown;
        }
        return snapshot;
    }

    public LadderScanResult StepScan()
    {
        var sink = new LadderDiagnosticSink();
        _scanCount++;

        foreach (var (instance, owners) in _sharedInstances)
        {
            sink.Warning(
                LadderSimulationCodes.SharedInstance,
                $"Instance '{instance}' is driven by more than one element ({owners}); the last one evaluated in a scan wins.",
                networkId: null);
        }

        for (var networkIndex = 0; networkIndex < Program.Networks.Count; networkIndex++)
        {
            var network = Program.Networks[networkIndex];
            if (network is null) continue;
            try
            {
                EvaluateNetwork(network, networkIndex, sink);
            }
            catch (Exception ex)
            {
                // One broken rung must not abort the scan: the remaining networks still run and the fault is reported.
                sink.Error(LadderSimulationCodes.NetworkEvaluationError, $"Network '{network.Id}' could not be evaluated: {ex.Message}", network.Id);
            }
        }

        return new LadderScanResult(_scanCount, _scanCount * (double)ScanCycleMs, sink.Items);
    }

    public void Reset()
    {
        _scanCount = 0;
        _contactEdgeMemory.Clear();
        _instanceInputMemory.Clear();
        _values.Clear();
        foreach (var variable in _index.Ordered)
            _values[variable.Name] = InitialValueOf(variable);
    }

    // ---- Scan ------------------------------------------------------------------------------------------------

    private void EvaluateNetwork(LadderNetwork network, int networkIndex, LadderDiagnosticSink sink)
    {
        var elements = network.Elements;
        var connections = network.Connections;

        var byId = new Dictionary<string, LadderElement>(StringComparer.Ordinal);
        foreach (var element in elements)
            if (!string.IsNullOrEmpty(element.Id)) byId[element.Id] = element;

        // Contact/compare conditions are sampled once per network per scan: edge contacts must consume exactly one
        // edge per scan, and power propagation must not re-sample values while it iterates.
        var conducts = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var element in elements)
        {
            if (!LadderIrSchema.ConductsPower(element)) continue;
            conducts[element.Id] = Conducts(element, network, networkIndex, sink);
        }

        var poweredIn = new HashSet<string>(StringComparer.Ordinal);
        var poweredOut = new HashSet<string>(StringComparer.Ordinal) { LadderNetwork.LeftRailId };

        // Monotone propagation to a fixed point; bounded so a malformed graph can never spin.
        for (var pass = 0; pass < elements.Count + 2; pass++)
        {
            var nextIn = new HashSet<string>(StringComparer.Ordinal);
            foreach (var connection in connections)
            {
                if (connection.FromPort != LadderElement.OutPort || connection.ToPort != LadderElement.InPort) continue;
                if (!poweredOut.Contains(connection.FromElementId)) continue;
                if (!byId.ContainsKey(connection.ToElementId)) continue;
                nextIn.Add(connection.ToElementId);
            }

            var nextOut = new HashSet<string>(StringComparer.Ordinal) { LadderNetwork.LeftRailId };
            foreach (var element in elements)
            {
                if (!nextIn.Contains(element.Id)) continue;
                if (!conducts.TryGetValue(element.Id, out var open) || !open) continue;
                nextOut.Add(element.Id);
            }

            if (nextIn.SetEquals(poweredIn) && nextOut.SetEquals(poweredOut)) break;
            poweredIn = nextIn;
            poweredOut = nextOut;
        }

        foreach (var element in elements)
        {
            if (!LadderIrSchema.IsTerminal(element)) continue;
            if (element is PowerRailRight) continue;
            ExecuteTerminal(element, poweredIn.Contains(element.Id), network, sink);
        }
    }

    private bool Conducts(LadderElement element, LadderNetwork network, int networkIndex, LadderDiagnosticSink sink) => element switch
    {
        NormallyOpenContact => ReadBool(element.Variable, network, element.Id, sink),
        NormallyClosedContact => !ReadBool(element.Variable, network, element.Id, sink),
        PositiveEdgeContact => EdgeOf(element, rising: true, network, networkIndex, sink),
        NegativeEdgeContact => EdgeOf(element, rising: false, network, networkIndex, sink),
        Compare compare => EvaluateCompare(compare, network, sink),
        _ => true
    };

    private bool EdgeOf(LadderElement element, bool rising, LadderNetwork network, int networkIndex, LadderDiagnosticSink sink)
    {
        var current = ReadBool(element.Variable, network, element.Id, sink);
        // Element ids are unique within one network only (LadderIr: "Stable unique id within the network"), so the edge
        // history is scoped by network position: two rungs may both hold a contact named "C1" and each keeps its own edges.
        var key = $"{networkIndex}|{element.Id}";
        _contactEdgeMemory.TryGetValue(key, out var previous);
        _contactEdgeMemory[key] = current;
        return rising ? current && !previous : !current && previous;
    }

    private bool EvaluateCompare(Compare compare, LadderNetwork network, LadderDiagnosticSink sink)
    {
        if (!Compare.Operators.Contains(compare.Operator, StringComparer.Ordinal))
        {
            sink.Error(
                LadderSimulationCodes.InvalidOperand,
                $"Compare operator '{compare.Operator}' is not one of {string.Join(", ", Compare.Operators)}.",
                network.Id, compare.Id);
            return false;
        }
        if (!TryResolveOperand(compare.OperandA, network, compare.Id, sink, out var a)) return false;
        if (!TryResolveOperand(compare.OperandB, network, compare.Id, sink, out var b)) return false;
        return LadderValueOperations.Compare(a, b, compare.Operator);
    }

    // ---- Terminals -------------------------------------------------------------------------------------------

    private void ExecuteTerminal(LadderElement element, bool powered, LadderNetwork network, LadderDiagnosticSink sink)
    {
        switch (element)
        {
            case OutputCoil coil:
                WriteVariable(coil.Variable, LadderValue.Of(powered), network, coil.Id, sink);
                break;
            case SetCoil coil:
                if (powered) WriteVariable(coil.Variable, LadderValue.Of(true), network, coil.Id, sink);
                break;
            case ResetCoil coil:
                if (powered) WriteVariable(coil.Variable, LadderValue.Of(false), network, coil.Id, sink);
                break;
            case NegatedCoil coil:
                WriteVariable(coil.Variable, LadderValue.Of(!powered), network, coil.Id, sink);
                break;

            case TimerOn timer:
                ExecuteTimer(timer, timer.Instance, timer.Preset, TimerMode.On, powered, network, sink);
                break;
            case TimerOff timer:
                ExecuteTimer(timer, timer.Instance, timer.Preset, TimerMode.Off, powered, network, sink);
                break;
            case TimerPulse timer:
                ExecuteTimer(timer, timer.Instance, timer.Preset, TimerMode.Pulse, powered, network, sink);
                break;

            case CounterUp counter:
                ExecuteCounterUp(counter, powered, network, sink);
                break;
            case CounterDown counter:
                ExecuteCounterDown(counter, powered, network, sink);
                break;
            case CounterUpDown counter:
                ExecuteCounterUpDown(counter, powered, network, sink);
                break;

            case Move move:
                if (powered) ExecuteMove(move, network, sink);
                break;
            case Arithmetic arithmetic:
                if (powered) ExecuteArithmetic(arithmetic, network, sink);
                break;

            // Reported whether or not power reaches them: an unsupported instruction is a program defect, and silently
            // skipping it in a de-energised rung would hide the defect until the rung happens to be energised.
            case FunctionBlockCall call:
                Unsupported(element, $"Function-block call '{call.BlockType}' (instance '{call.Instance}')", network, sink);
                break;
            case VendorInstruction instruction:
                Unsupported(element, $"Vendor instruction '{instruction.Vendor}.{instruction.InstructionCode}'", network, sink);
                break;

            default:
                break;
        }
    }

    private enum TimerMode { On, Off, Pulse }

    private void ExecuteTimer(LadderElement element, string? instance, string? preset, TimerMode mode, bool powered, LadderNetwork network, LadderDiagnosticSink sink)
    {
        if (string.IsNullOrWhiteSpace(instance))
        {
            sink.Error(LadderSimulationCodes.WriteRejected, $"Timer element '{element.Id}' has no instance name.", network.Id, element.Id);
            return;
        }

        var qName = $"{instance}.Q";
        var etName = $"{instance}.ET";
        var previousInput = RememberInstanceInput(instance, "IN", powered);
        var pt = ResolveTimePreset(preset, network, element.Id, sink);
        var et = ReadTime(etName);
        var q = ReadBoolRaw(qName);

        var next = mode switch
        {
            TimerMode.On => LadderSimulationBlocks.StepTon(powered, et, pt, ScanCycleMs),
            TimerMode.Off => LadderSimulationBlocks.StepTof(powered, previousInput, et, pt, ScanCycleMs),
            _ => LadderSimulationBlocks.StepTp(powered, previousInput, q, et, pt, ScanCycleMs)
        };

        SetMember(instance, "Q", LadderValue.Of(next.Q), network, element.Id, sink);
        SetMember(instance, "ET", LadderValue.Of(next.ET), network, element.Id, sink);
    }

    private void ExecuteCounterUp(CounterUp counter, bool powered, LadderNetwork network, LadderDiagnosticSink sink)
    {
        if (string.IsNullOrWhiteSpace(counter.Instance))
        {
            sink.Error(LadderSimulationCodes.WriteRejected, $"Counter element '{counter.Id}' has no instance name.", network.Id, counter.Id);
            return;
        }

        var previousInput = RememberInstanceInput(counter.Instance, "IN", powered);
        var reset = ReadOptionalBool(counter.Reset, network, counter.Id, sink);
        var pv = ResolveCounterPreset(counter.Preset, network, counter.Id, sink);
        var (cv, q) = LadderSimulationBlocks.StepCtu(powered, previousInput, reset, ReadInt($"{counter.Instance}.CV"), pv);

        SetMember(counter.Instance, "CV", LadderValue.Of(cv), network, counter.Id, sink);
        SetMember(counter.Instance, "Q", LadderValue.Of(q), network, counter.Id, sink);
    }

    private void ExecuteCounterDown(CounterDown counter, bool powered, LadderNetwork network, LadderDiagnosticSink sink)
    {
        if (string.IsNullOrWhiteSpace(counter.Instance))
        {
            sink.Error(LadderSimulationCodes.WriteRejected, $"Counter element '{counter.Id}' has no instance name.", network.Id, counter.Id);
            return;
        }

        var previousInput = RememberInstanceInput(counter.Instance, "IN", powered);
        var load = ReadOptionalBool(counter.Load, network, counter.Id, sink);
        var pv = ResolveCounterPreset(counter.Preset, network, counter.Id, sink);
        var (cv, q) = LadderSimulationBlocks.StepCtd(powered, previousInput, load, ReadInt($"{counter.Instance}.CV"), pv);

        SetMember(counter.Instance, "CV", LadderValue.Of(cv), network, counter.Id, sink);
        SetMember(counter.Instance, "Q", LadderValue.Of(q), network, counter.Id, sink);
    }

    private void ExecuteCounterUpDown(CounterUpDown counter, bool powered, LadderNetwork network, LadderDiagnosticSink sink)
    {
        if (string.IsNullOrWhiteSpace(counter.Instance))
        {
            sink.Error(LadderSimulationCodes.WriteRejected, $"Counter element '{counter.Id}' has no instance name.", network.Id, counter.Id);
            return;
        }

        var previousUp = RememberInstanceInput(counter.Instance, "IN", powered);
        var countDown = ReadOptionalBool(counter.CountDown, network, counter.Id, sink);
        var previousDown = RememberInstanceInput(counter.Instance, "CD", countDown);
        var reset = ReadOptionalBool(counter.Reset, network, counter.Id, sink);
        var load = ReadOptionalBool(counter.Load, network, counter.Id, sink);
        var pv = ResolveCounterPreset(counter.Preset, network, counter.Id, sink);

        var (cv, qu, qd) = LadderSimulationBlocks.StepCtud(
            powered, previousUp, countDown, previousDown, reset, load, ReadInt($"{counter.Instance}.CV"), pv);

        SetMember(counter.Instance, "CV", LadderValue.Of(cv), network, counter.Id, sink);
        SetMember(counter.Instance, "QU", LadderValue.Of(qu), network, counter.Id, sink);
        SetMember(counter.Instance, "QD", LadderValue.Of(qd), network, counter.Id, sink);
    }

    private void ExecuteMove(Move move, LadderNetwork network, LadderDiagnosticSink sink)
    {
        if (!TryResolveOperand(move.Source, network, move.Id, sink, out var source)) return;
        WriteVariable(move.Target, source, network, move.Id, sink);
    }

    private void ExecuteArithmetic(Arithmetic arithmetic, LadderNetwork network, LadderDiagnosticSink sink)
    {
        if (!Arithmetic.Operators.Contains(arithmetic.Operator, StringComparer.Ordinal))
        {
            sink.Error(
                LadderSimulationCodes.InvalidOperand,
                $"Arithmetic operator '{arithmetic.Operator}' is not one of {string.Join(", ", Arithmetic.Operators)}.",
                network.Id, arithmetic.Id);
            return;
        }
        if (!TryResolveOperand(arithmetic.OperandA, network, arithmetic.Id, sink, out var a)) return;
        if (!TryResolveOperand(arithmetic.OperandB, network, arithmetic.Id, sink, out var b)) return;

        var real = a.Kind == LadderValueKind.Real
                   || b.Kind == LadderValueKind.Real
                   || _index.Find(arithmetic.Target)?.ValueKind == LadderValueKind.Real;

        switch (LadderValueOperations.TryArithmetic(arithmetic.Operator, a, b, real, out var result))
        {
            case ArithmeticOutcome.Success:
                WriteVariable(arithmetic.Target, result, network, arithmetic.Id, sink);
                break;
            case ArithmeticOutcome.DivisionByZero:
                sink.Error(
                    LadderSimulationCodes.DivisionByZero,
                    $"'{arithmetic.Id}' divides by zero ({arithmetic.OperandA} {arithmetic.Operator} {arithmetic.OperandB}); target '{arithmetic.Target}' is left unchanged.",
                    network.Id, arithmetic.Id);
                break;
            default:
                sink.Error(
                    LadderSimulationCodes.InvalidOperand,
                    $"Arithmetic operator '{arithmetic.Operator}' is not supported.",
                    network.Id, arithmetic.Id);
                break;
        }
    }

    private static void Unsupported(LadderElement element, string description, LadderNetwork network, LadderDiagnosticSink sink)
        => sink.Error(
            LadderSimulationCodes.UnsupportedElement,
            $"{description} (element '{element.Id}') has no Level-1 simulation semantics and was not executed.",
            network.Id, element.Id);

    // ---- Value access ----------------------------------------------------------------------------------------

    private bool ReadBool(string? variable, LadderNetwork network, string elementId, LadderDiagnosticSink sink)
    {
        if (string.IsNullOrWhiteSpace(variable))
        {
            sink.Error(LadderSimulationCodes.InvalidOperand, $"Element '{elementId}' has no variable reference.", network.Id, elementId);
            return false;
        }

        var info = _index.Find(variable);
        if (info is null)
        {
            sink.Error(LadderSimulationCodes.UnknownVariable, $"Variable '{variable}' is not in the project variable table.", network.Id, elementId);
            return false;
        }
        if (info.IsInstanceRoot)
        {
            sink.Error(
                LadderSimulationCodes.InvalidOperand,
                $"'{variable}' is a function-block instance and has no scalar value; reference a member such as '{variable}.Q'.",
                network.Id, elementId);
            return false;
        }
        return _values.TryGetValue(info.Name, out var value) && value.IsTruthy();
    }

    private bool ReadBoolRaw(string name) => _values.TryGetValue(name, out var value) && value.IsTruthy();

    private long ReadInt(string name) => _values.TryGetValue(name, out var value) ? value.AsInt() : 0;

    private TimeSpan ReadTime(string name) => _values.TryGetValue(name, out var value) ? value.AsTime() : TimeSpan.Zero;

    /// <summary>
    /// A counter control input that the IR leaves unconfigured (Reset, Load, CountDown are nullable) reads FALSE:
    /// an absent input is a released input, never an active one.
    /// </summary>
    private bool ReadOptionalBool(string? variable, LadderNetwork network, string elementId, LadderDiagnosticSink sink)
        => !string.IsNullOrWhiteSpace(variable) && ReadBool(variable, network, elementId, sink);

    /// <summary>Returns the value of <paramref name="instance"/>'s <paramref name="input"/> as seen by the previous scan, then stores the current one.</summary>
    private bool RememberInstanceInput(string instance, string input, bool current)
    {
        var key = $"{instance}|{input}";
        _instanceInputMemory.TryGetValue(key, out var previous);
        _instanceInputMemory[key] = current;
        return previous;
    }

    private bool TryResolveOperand(string? operand, LadderNetwork network, string elementId, LadderDiagnosticSink sink, out LadderValue value)
    {
        value = LadderValue.Unknown;
        if (string.IsNullOrWhiteSpace(operand))
        {
            sink.Error(LadderSimulationCodes.InvalidOperand, $"Element '{elementId}' has an empty operand.", network.Id, elementId);
            return false;
        }

        var text = operand.Trim();
        var info = _index.Find(text);
        if (info is not null)
        {
            if (info.IsInstanceRoot)
            {
                sink.Error(
                    LadderSimulationCodes.InvalidOperand,
                    $"'{text}' is a function-block instance and has no scalar value; reference a member such as '{text}.Q'.",
                    network.Id, elementId);
                return false;
            }
            if (_values.TryGetValue(info.Name, out value)) return true;
            sink.Error(LadderSimulationCodes.InvalidOperand, $"Variable '{text}' has no value.", network.Id, elementId);
            return false;
        }

        if (LadderConditionGraph.IsIdentifier(text))
        {
            sink.Error(LadderSimulationCodes.UnknownVariable, $"Variable '{text}' is not in the project variable table.", network.Id, elementId);
            return false;
        }

        if (LadderValue.TryParse(text, null, out value) && !value.IsUnknown) return true;

        sink.Error(LadderSimulationCodes.InvalidOperand, $"Operand '{text}' is neither a known variable nor a literal.", network.Id, elementId);
        return false;
    }

    private TimeSpan ResolveTimePreset(string? preset, LadderNetwork network, string elementId, LadderDiagnosticSink sink)
    {
        if (!string.IsNullOrWhiteSpace(preset))
        {
            var text = preset.Trim();
            var info = _index.Find(text);
            if (info is not null && !info.IsInstanceRoot && _values.TryGetValue(info.Name, out var value)) return value.AsTime();
            if (LadderValue.TryParseTime(text, out var literal)) return literal;
        }

        sink.Error(
            LadderSimulationCodes.InvalidPreset,
            $"Timer preset '{preset}' is neither a TIME literal (T#3s, T#500ms) nor a TIME variable; preset 0 is used.",
            network.Id, elementId);
        return TimeSpan.Zero;
    }

    private long ResolveCounterPreset(string? preset, LadderNetwork network, string elementId, LadderDiagnosticSink sink)
    {
        if (!string.IsNullOrWhiteSpace(preset))
        {
            var text = preset.Trim();
            var info = _index.Find(text);
            if (info is not null && !info.IsInstanceRoot && _values.TryGetValue(info.Name, out var value)) return value.AsInt();
            if (LadderValueOperations.TryParseInt64(text, out var literal)) return literal;
        }

        sink.Error(
            LadderSimulationCodes.InvalidPreset,
            $"Counter preset '{preset}' is neither an integer literal nor a numeric variable; preset 0 is used.",
            network.Id, elementId);
        return 0;
    }

    private void SetMember(string instance, string member, LadderValue value, LadderNetwork network, string elementId, LadderDiagnosticSink sink)
    {
        var name = $"{instance}.{member}";
        var info = _index.Find(name);
        if (info is null)
        {
            sink.Error(LadderSimulationCodes.WriteRejected, $"Instance member '{name}' is not known to the simulator.", network.Id, elementId);
            return;
        }
        _values[name] = LadderValueOperations.Coerce(value, info.ValueKind);
    }

    private void WriteVariable(string? target, LadderValue value, LadderNetwork network, string elementId, LadderDiagnosticSink sink)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            sink.Error(LadderSimulationCodes.WriteRejected, $"Element '{elementId}' has no target variable.", network.Id, elementId);
            return;
        }

        var info = _index.Find(target);
        if (info is null)
        {
            sink.Error(LadderSimulationCodes.WriteRejected, $"Target variable '{target}' is not in the project variable table.", network.Id, elementId);
            return;
        }
        if (info.IsInstanceRoot)
        {
            sink.Error(
                LadderSimulationCodes.WriteRejected,
                $"'{target}' is a function-block instance and cannot be assigned as a scalar.",
                network.Id, elementId);
            return;
        }
        _values[info.Name] = LadderValueOperations.Coerce(value, info.ValueKind);
    }

    // ---- Setup -----------------------------------------------------------------------------------------------

    /// <summary>
    /// A name a scenario may drive: known, scalar (never an instance root or a composite member such as <c>T1.Q</c>,
    /// which the interface exposes as read-only), not declared constant and not written by any element.
    /// Element-driven values are outputs (<see cref="Outputs"/>), so a scenario cannot silently force the result of a rung.
    /// </summary>
    private bool TryResolveWritable(string? variable, out LadderSimulatedVariable info)
    {
        info = default!;
        var found = _index.Find(variable);
        if (found is null || found.IsInstanceRoot || found.IsInstanceMember) return false;
        if (found.Kind == VariableKind.Constant) return false;
        if (_index.IsWritten(found.Name)) return false;
        info = found;
        return true;
    }

    private IReadOnlyList<string> BuildInputs()
    {
        var inputs = new List<string>();
        foreach (var variable in _index.Ordered)
        {
            if (variable.IsInstanceRoot || variable.IsInstanceMember) continue;
            if (variable.Kind == VariableKind.Constant) continue;
            if (variable.ValueKind == LadderValueKind.Unknown) continue;
            if (_index.IsWritten(variable.Name)) continue;
            inputs.Add(variable.Name);
        }
        return inputs;
    }

    private static LadderValue InitialValueOf(LadderSimulatedVariable variable)
    {
        if (variable.IsInstanceRoot) return LadderValue.Unknown;
        if (!string.IsNullOrWhiteSpace(variable.InitialValue)
            && LadderValue.TryParse(variable.InitialValue, variable.DataType, out var parsed)
            && !parsed.IsUnknown)
        {
            return LadderValueOperations.Coerce(parsed, variable.ValueKind);
        }

        return variable.ValueKind switch
        {
            LadderValueKind.Bool => LadderValue.Of(false),
            LadderValueKind.Int => LadderValue.Of(0L),
            LadderValueKind.Real => LadderValue.Of(0.0),
            LadderValueKind.Time => LadderValue.Of(TimeSpan.Zero),
            LadderValueKind.Text => LadderValue.Of(string.Empty),
            _ => LadderValue.Unknown
        };
    }

    /// <summary>Instances referenced by more than one element: the result of a scan then depends on element order (SIM-008).</summary>
    private static List<(string Instance, string Owners)> FindSharedInstances(LadderProgram program)
    {
        var owners = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var network in program.Networks)
        {
            if (network?.Elements is null) continue;
            foreach (var element in network.Elements)
            {
                var instance = element switch
                {
                    TimerOn timer => timer.Instance,
                    TimerOff timer => timer.Instance,
                    TimerPulse timer => timer.Instance,
                    CounterUp counter => counter.Instance,
                    CounterDown counter => counter.Instance,
                    CounterUpDown counter => counter.Instance,
                    _ => null
                };
                if (string.IsNullOrWhiteSpace(instance)) continue;
                if (!owners.TryGetValue(instance, out var list)) owners[instance] = list = [];
                list.Add(network.Id is null ? element.Id : $"{network.Id}/{element.Id}");
            }
        }

        return owners
            .Where(pair => pair.Value.Count > 1)
            .Select(pair => (pair.Key, string.Join(", ", pair.Value)))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToList();
    }
}
