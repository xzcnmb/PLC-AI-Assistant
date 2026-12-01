using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Ladder.Builder;

/// <summary>Coil terminal forms accepted by <see cref="LadderProgramBuilder.AddCoil"/>.</summary>
public enum CoilForm { Output, Set, Reset, Negated }

/// <summary>IEC timer forms accepted by <see cref="LadderProgramBuilder.AddTimer"/>.</summary>
public enum TimerForm { On, Off, Pulse }

/// <summary>IEC counter forms accepted by <see cref="LadderProgramBuilder.AddCounter"/>.</summary>
public enum CounterForm { Up, Down, UpDown }

/// <summary>
/// Stable machine-readable codes emitted by <see cref="LadderProgramBuilder"/> (edge-level) and by
/// <see cref="LadderIrInvariants"/> (program-level). Documented here so callers and tests can branch on codes instead of
/// on message text.
/// <list type="bullet">
/// <item><c>LDRB-001</c> Error — edge references an element id that does not exist in the network.</item>
/// <item><c>LDRB-002</c> Error — edge uses a port name other than <c>Out</c> (source) / <c>In</c> (target).</item>
/// <item><c>LDRB-003</c> Error — the named element has no such port (PortRules; for example timers, counters, coils, Move,
/// Arithmetic and function-block calls have no <c>Out</c> pin, the left rail has no <c>In</c> pin, and a rung comment has no ports at all).</item>
/// <item><c>LDRB-004</c> Warning — duplicate edge ignored.</item>
/// <item><c>LDRB-005</c> Error — self edge (an element feeding itself) rejected.</item>
/// <item><c>LDRB-006</c> Warning — a parallel branch group was closed but never joined by a following element, so its paths dangle.</item>
/// <item><c>LDRB-020</c> Error — program contains no networks.</item>
/// <item><c>LDRB-021</c> Error — duplicate network id.</item>
/// <item><c>LDRB-022</c> Error — network is missing a rail, has a duplicated rail, or uses a rail id for the wrong rail kind.</item>
/// <item><c>LDRB-023</c> Error — duplicate element id inside a network.</item>
/// <item><c>LDRB-024</c> Error — connection references an element that is not in the network.</item>
/// <item><c>LDRB-025</c> Error — connection uses a port the element does not own (PortRules).</item>
/// <item><c>LDRB-026</c> Error — terminal element (coil, timer, counter, data block) is not fed by any <c>In</c> connection.</item>
/// <item><c>LDRB-027</c> Warning — element with an <c>Out</c> port has no outgoing connection (dangling path).</item>
/// <item><c>LDRB-028</c> Error — element is missing a required text property (variable, instance, preset, operand, …).</item>
/// <item><c>LDRB-029</c> Error — Compare/Arithmetic operator is not in the schema's operator set.</item>
/// <item><c>LDRB-030</c> Error — duplicate connection (same endpoints and ports).</item>
/// <item><c>LDRB-031</c> Warning — a connection targets the right power rail; the IR never wires it (the renderer draws it).</item>
/// </list>
/// </summary>
public static class LadderBuilderDiagnosticCodes
{
    public const string UnknownEndpoint = "LDRB-001";
    public const string PortNameInvalid = "LDRB-002";
    public const string PortNotOwnedByElement = "LDRB-003";
    public const string DuplicateEdge = "LDRB-004";
    public const string SelfReference = "LDRB-005";
    public const string BranchGroupWithoutJoin = "LDRB-006";

    public const string EmptyProgram = "LDRB-020";
    public const string DuplicateNetworkId = "LDRB-021";
    public const string RailMissingOrInvalid = "LDRB-022";
    public const string DuplicateElementId = "LDRB-023";
    public const string ConnectionEndpointMissing = "LDRB-024";
    public const string ConnectionPortNotOwned = "LDRB-025";
    public const string TerminalNotFed = "LDRB-026";
    public const string DanglingOutPort = "LDRB-027";
    public const string MissingRequiredText = "LDRB-028";
    public const string UnknownOperator = "LDRB-029";
    public const string DuplicateConnection = "LDRB-030";
    public const string RightRailConnected = "LDRB-031";
}

/// <summary>
/// Thrown when the fluent builder is driven in a way that cannot produce a well-formed rung: a structural API misuse
/// (unbalanced <c>BeginBranch</c>/<c>EndBranch</c>, re-anchoring inside an open branch, duplicate element id, missing
/// element text, unknown element id passed to <see cref="LadderProgramBuilder.At"/>).
/// Problems that concern a single edge or the finished program are reported as <see cref="LadderDiagnostic"/>s instead
/// (see <see cref="LadderBuilderDiagnosticCodes"/>), never silently dropped.
/// </summary>
public sealed class LadderBuilderException : Exception
{
    public LadderBuilderException(string message) : base(message) { }
}

/// <summary>
/// Streaming (fluent) producer for the ladder IR. Every produced <see cref="LadderProgram"/> satisfies the IR invariants
/// checked by <see cref="LadderIrInvariants.Validate(LadderProgram)"/>:
/// <list type="bullet">
/// <item>Each network always contains exactly one <see cref="PowerRailLeft"/> (id <c>RAIL_L</c>) and one
/// <see cref="PowerRailRight"/> (id <c>RAIL_R</c>). The right rail is appended when the network is closed and is never wired.</item>
/// <item>Elements are appended in call order; layout is never stored (the renderer derives it from the graph).</item>
/// <item>Every edge is <c>Out → In</c> between existing elements and respects <see cref="LadderIrSchema.HasInPort"/> /
/// <see cref="LadderIrSchema.HasOutPort"/>: coils, timers, counters, Move, Arithmetic, function-block calls and vendor
/// instructions are rung terminals (no <c>Out</c> pin), so they cannot be wired onwards.</item>
/// </list>
/// Usage model — a <b>cursor</b> carries "the power source(s) for the next element":
/// <list type="bullet">
/// <item><see cref="AddNetwork"/> starts a network and points the cursor at the left rail. <see cref="WithLeftRail"/>
/// re-anchors it (start of a new rung inside the same network).</item>
/// <item>Each <c>Add*</c> element call is wired from the cursor and then becomes the new cursor when it has an
/// <c>Out</c> port; a terminal element (coil/timer/counter/…) closes the rung and clears the cursor. A following element
/// then starts from the left rail unless the cursor is re-anchored with <see cref="At"/>, which is how a fork to several
/// terminals is expressed.</item>
/// <item><see cref="BeginBranch"/>/<see cref="EndBranch"/> delimit one path of a parallel group. The first
/// <see cref="BeginBranch"/> records the fork (the current cursor); each <see cref="EndBranch"/> keeps the finished
/// path's ends; a following <see cref="BeginBranch"/> starts a sibling path from the same fork; the first element added
/// afterwards is the join and is fed by all path ends. Nested groups behave the same way.</item>
/// </list>
/// </summary>
public sealed class LadderProgramBuilder
{
    private readonly string _programId;
    private string? _title;
    private readonly List<LadderNetwork> _networks = [];
    private readonly List<LadderDiagnostic> _diagnostics = [];

    private string? _networkId;
    private string? _networkTitle;
    private string? _networkComment;
    private readonly List<string> _networkRequirementIds = [];
    private readonly List<LadderElement> _elements = [];
    private readonly List<LadderConnection> _connections = [];
    private readonly Dictionary<string, LadderElement> _index = new(StringComparer.Ordinal);

    private List<string> _cursor = [];
    private readonly Stack<BranchFrame> _branches = new();
    private BranchFrame? _closedBranch;

    private LadderProgramBuilder(string programId, string? title)
    {
        _programId = programId;
        _title = title;
    }

    /// <summary>Diagnostics reported so far (edge-level problems and Build-time warnings such as <c>LDRB-006</c>).</summary>
    public IReadOnlyList<LadderDiagnostic> Diagnostics => _diagnostics;

    /// <summary>True when at least one reported diagnostic is an Error.</summary>
    public bool HasErrors => _diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    /// <summary>Creates a builder for a program id (the program identity in the IR, <see cref="LadderProgram.ProgramId"/>).</summary>
    public static LadderProgramBuilder Create(string programId, string? title = null)
    {
        if (string.IsNullOrWhiteSpace(programId))
            throw new LadderBuilderException("A program id is required.");
        return new LadderProgramBuilder(programId.Trim(), title);
    }

    /// <summary>Sets/replaces the program title.</summary>
    public LadderProgramBuilder WithTitle(string? title)
    {
        _title = title;
        return this;
    }

    /// <summary>
    /// Closes the network currently being edited (if any) and starts a new one. The left rail is added immediately and the
    /// cursor points at it; the right rail is appended when the network is closed by <see cref="Build"/> or by the next
    /// <see cref="AddNetwork"/>.
    /// </summary>
    public LadderProgramBuilder AddNetwork(string id, string? title = null, string? comment = null, params string[] sourceRequirementIds)
    {
        if (_branches.Count > 0)
            throw new LadderBuilderException($"Network '{id}' cannot start: {_branches.Count} parallel branch(es) opened with BeginBranch() have no matching EndBranch().");
        if (_closedBranch is not null)
            throw new LadderBuilderException($"Network '{id}' cannot start: the parallel branch group forked at '{ForkText(_closedBranch)}' was closed with EndBranch() but no element joined it; add the join element first.");
        if (string.IsNullOrWhiteSpace(id))
            throw new LadderBuilderException("A network id is required.");

        FlushNetwork();

        _networkId = id.Trim();
        _networkTitle = title;
        _networkComment = comment;
        _networkRequirementIds.Clear();
        if (sourceRequirementIds.Length > 0) _networkRequirementIds.AddRange(sourceRequirementIds);

        AddElement(new PowerRailLeft { Id = LadderNetwork.LeftRailId, Comment = "Left power rail" });
        _cursor = [LadderNetwork.LeftRailId];
        return this;
    }

    /// <summary>
    /// Re-anchors the cursor at the left power rail, i.e. starts a new rung inside the current network. Creates a default
    /// network (<c>N1</c>, <c>N2</c>, …) when none is open yet.
    /// </summary>
    public LadderProgramBuilder WithLeftRail()
    {
        EnsureNetwork();
        if (_branches.Count > 0)
            throw new LadderBuilderException("WithLeftRail() cannot be used inside an open BeginBranch()/EndBranch() pair.");
        _closedBranch = null;
        _cursor = [LadderNetwork.LeftRailId];
        return this;
    }

    /// <summary>
    /// Points the cursor at the <c>Out</c> port of an existing element. This is how a contact output feeds several
    /// terminals (fan-out), or how a rung continues after a terminal element.
    /// </summary>
    public LadderProgramBuilder At(string elementId)
    {
        EnsureNetwork();
        var element = Find(elementId) ?? throw new LadderBuilderException($"Element '{elementId}' does not exist in network '{_networkId}'.");
        if (!LadderIrSchema.HasOutPort(element))
            throw new LadderBuilderException($"Element '{elementId}' ({LadderIrSchema.KindOf(element)}) has no '{LadderElement.OutPort}' port and cannot feed another element; only rails, contacts and Compare conduct power onwards.");
        if (_branches.Count > 0)
            throw new LadderBuilderException("At() cannot be used inside an open BeginBranch()/EndBranch() pair.");
        _closedBranch = null;
        _cursor = [element.Id];
        return this;
    }

    /// <summary>Adds a contact (normally open, normally closed, or a rising/falling edge contact) in series with the cursor.</summary>
    public LadderProgramBuilder AddContact(
        string id,
        string variable,
        ContactForm form = ContactForm.NormallyOpen,
        string? comment = null,
        params string[] sourceRequirementIds)
    {
        var name = RequireText(variable, "variable", "A contact");
        LadderElement element = form switch
        {
            ContactForm.NormallyClosed => new NormallyClosedContact { Id = id, Comment = comment, SourceRequirementIds = sourceRequirementIds },
            ContactForm.RisingEdge => new PositiveEdgeContact { Id = id, Comment = comment, SourceRequirementIds = sourceRequirementIds },
            ContactForm.FallingEdge => new NegativeEdgeContact { Id = id, Comment = comment, SourceRequirementIds = sourceRequirementIds },
            _ => new NormallyOpenContact { Id = id, Comment = comment, SourceRequirementIds = sourceRequirementIds }
        };
        element = element with { Variable = name };
        return Append(element);
    }

    /// <summary>Adds a rising edge contact (<c>|P|</c>): conducts for one scan on a FALSE→TRUE edge of <paramref name="variable"/>.</summary>
    public LadderProgramBuilder AddRisingEdgeContact(string id, string variable, string? comment = null, params string[] sourceRequirementIds)
        => AddContact(id, variable, ContactForm.RisingEdge, comment, sourceRequirementIds);

    /// <summary>Adds a falling edge contact (<c>|N|</c>): conducts for one scan on a TRUE→FALSE edge of <paramref name="variable"/>.</summary>
    public LadderProgramBuilder AddFallingEdgeContact(string id, string variable, string? comment = null, params string[] sourceRequirementIds)
        => AddContact(id, variable, ContactForm.FallingEdge, comment, sourceRequirementIds);

    /// <summary>Adds a coil terminal: output <c>()</c>, set <c>(S)</c>, reset <c>(R)</c> or negated <c>(/)</c>.</summary>
    public LadderProgramBuilder AddCoil(
        string id,
        string variable,
        CoilForm form = CoilForm.Output,
        string? comment = null,
        params string[] sourceRequirementIds)
    {
        var name = RequireText(variable, "variable", "A coil");
        LadderElement element = form switch
        {
            CoilForm.Set => new SetCoil { Id = id, Comment = comment, SourceRequirementIds = sourceRequirementIds },
            CoilForm.Reset => new ResetCoil { Id = id, Comment = comment, SourceRequirementIds = sourceRequirementIds },
            CoilForm.Negated => new NegatedCoil { Id = id, Comment = comment, SourceRequirementIds = sourceRequirementIds },
            _ => new OutputCoil { Id = id, Comment = comment, SourceRequirementIds = sourceRequirementIds }
        };
        element = element with { Variable = name };
        return Append(element);
    }

    /// <summary>Adds a Compare used as a contact (<c>In → Out</c> conducts while the comparison is true).</summary>
    public LadderProgramBuilder AddCompare(
        string id,
        string @operator,
        string operandA,
        string operandB,
        string? comment = null,
        params string[] sourceRequirementIds)
        => Append(new Compare
        {
            Id = id,
            Operator = @operator,
            OperandA = RequireText(operandA, "operandA", "A compare"),
            OperandB = RequireText(operandB, "operandB", "A compare"),
            Comment = comment,
            SourceRequirementIds = sourceRequirementIds
        });

    /// <summary>Adds an IEC timer block (TON/TOF/TP). Timers are rung terminals: read the result as <c>{Instance}.Q</c> in another rung.</summary>
    public LadderProgramBuilder AddTimer(
        string id,
        string instance,
        string preset,
        TimerForm form = TimerForm.On,
        string? comment = null,
        params string[] sourceRequirementIds)
    {
        var name = RequireText(instance, "instance", "A timer");
        var time = RequireText(preset, "preset", "A timer");
        LadderElement element = form switch
        {
            TimerForm.Off => new TimerOff { Id = id, Instance = name, Preset = time, Comment = comment, SourceRequirementIds = sourceRequirementIds },
            TimerForm.Pulse => new TimerPulse { Id = id, Instance = name, Preset = time, Comment = comment, SourceRequirementIds = sourceRequirementIds },
            _ => new TimerOn { Id = id, Instance = name, Preset = time, Comment = comment, SourceRequirementIds = sourceRequirementIds }
        };
        return Append(element);
    }

    /// <summary>Adds an IEC counter block (CTU/CTD/CTUD). Counters are rung terminals: read the result as <c>{Instance}.Q</c> / <c>{Instance}.CV</c>.</summary>
    public LadderProgramBuilder AddCounter(
        string id,
        string instance,
        string preset,
        CounterForm form = CounterForm.Up,
        string? reset = null,
        string? load = null,
        string? countDown = null,
        string? comment = null,
        params string[] sourceRequirementIds)
    {
        var name = RequireText(instance, "instance", "A counter");
        var value = RequireText(preset, "preset", "A counter");
        LadderElement element = form switch
        {
            CounterForm.Down => new CounterDown { Id = id, Instance = name, Preset = value, Load = load, Comment = comment, SourceRequirementIds = sourceRequirementIds },
            CounterForm.UpDown => new CounterUpDown { Id = id, Instance = name, Preset = value, Reset = reset, Load = load, CountDown = countDown, Comment = comment, SourceRequirementIds = sourceRequirementIds },
            _ => new CounterUp { Id = id, Instance = name, Preset = value, Reset = reset, Comment = comment, SourceRequirementIds = sourceRequirementIds }
        };
        return Append(element);
    }

    /// <summary>Adds a MOVE data block: <c>Target := Source</c> while the rung is true.</summary>
    public LadderProgramBuilder AddMove(string id, string source, string target, string? comment = null, params string[] sourceRequirementIds)
        => Append(new Move
        {
            Id = id,
            Source = RequireText(source, "source", "A move"),
            Target = RequireText(target, "target", "A move"),
            Comment = comment,
            SourceRequirementIds = sourceRequirementIds
        });

    /// <summary>Adds an arithmetic data block: <c>Target := OperandA Operator OperandB</c> while the rung is true.</summary>
    public LadderProgramBuilder AddArithmetic(
        string id,
        string @operator,
        string operandA,
        string operandB,
        string target,
        string? comment = null,
        params string[] sourceRequirementIds)
        => Append(new Arithmetic
        {
            Id = id,
            Operator = @operator,
            OperandA = RequireText(operandA, "operandA", "An arithmetic block"),
            OperandB = RequireText(operandB, "operandB", "An arithmetic block"),
            Target = RequireText(target, "target", "An arithmetic block"),
            Comment = comment,
            SourceRequirementIds = sourceRequirementIds
        });

    /// <summary>Adds a function-block call (executed while the rung is true).</summary>
    public LadderProgramBuilder AddFunctionBlockCall(
        string id,
        string blockType,
        string instance,
        IReadOnlyDictionary<string, string>? arguments = null,
        string? comment = null,
        params string[] sourceRequirementIds)
        => Append(new FunctionBlockCall
        {
            Id = id,
            BlockType = RequireText(blockType, "blockType", "A function block call"),
            Instance = RequireText(instance, "instance", "A function block call"),
            Arguments = arguments ?? new Dictionary<string, string>(StringComparer.Ordinal),
            Comment = comment,
            SourceRequirementIds = sourceRequirementIds
        });

    /// <summary>Adds a vendor instruction (no IR equivalent; backends must reject unknown codes with an Error diagnostic).</summary>
    public LadderProgramBuilder AddVendorInstruction(
        string id,
        string vendor,
        string instructionCode,
        IReadOnlyList<string>? operands = null,
        string? comment = null,
        params string[] sourceRequirementIds)
        => Append(new VendorInstruction
        {
            Id = id,
            Vendor = RequireText(vendor, "vendor", "A vendor instruction"),
            InstructionCode = RequireText(instructionCode, "instructionCode", "A vendor instruction"),
            Operands = operands ?? [],
            Comment = comment,
            SourceRequirementIds = sourceRequirementIds
        });

    /// <summary>Adds a free-text comment. Comments are not part of the power flow: no edge is created and the cursor is unchanged.</summary>
    public LadderProgramBuilder AddRungComment(string id, string text)
    {
        EnsureNetwork();
        RequireText(text, "text", "A rung comment");
        AddElement(new RungComment { Id = id, Text = text });
        return this;
    }

    /// <summary>Starts a parallel path from the current cursor (fork). See the class remarks for the join rule.</summary>
    public LadderProgramBuilder BeginBranch()
    {
        EnsureNetwork();
        if (_closedBranch is not null)
        {
            // Sibling path of the fork that was closed last: reopen the same frame so every path shares one fork.
            var reopened = _closedBranch;
            _closedBranch = null;
            _branches.Push(reopened);
            _cursor = [.. reopened.Fork];
            return this;
        }

        var fork = _cursor.Count > 0 ? new List<string>(_cursor) : [LadderNetwork.LeftRailId];
        _branches.Push(new BranchFrame(fork));
        _cursor = [.. fork];
        return this;
    }

    /// <summary>
    /// Closes the current parallel path. The finished path's ends are remembered; the next element added at this level is
    /// the join (fed by every path end), unless another <see cref="BeginBranch"/> adds a sibling path first.
    /// </summary>
    public LadderProgramBuilder EndBranch()
    {
        EnsureNetwork();
        if (_branches.Count == 0)
            throw new LadderBuilderException("EndBranch() has no matching BeginBranch().");
        if (_closedBranch is not null)
            throw new LadderBuilderException($"EndBranch() was called while the parallel group forked at '{ForkText(_closedBranch)}' is still waiting for its join element; add the element that joins the group first.");

        var frame = _branches.Pop();
        frame.Ends.AddRange(_cursor);
        _closedBranch = frame;
        _cursor = [.. frame.Fork];
        return this;
    }

    /// <summary>
    /// Adds an <c>Out → In</c> edge between two existing elements. Illegal edges are reported in
    /// <see cref="Diagnostics"/> and are <b>not</b> added (codes <c>LDRB-001</c>…<c>LDRB-005</c>).
    /// </summary>
    public LadderProgramBuilder AddEdge(string fromElementId, string toElementId)
        => AddEdge(fromElementId, LadderElement.OutPort, toElementId, LadderElement.InPort);

    /// <summary>Adds an explicit edge with explicit port names. Illegal edges are reported and not added.</summary>
    public LadderProgramBuilder AddEdge(string fromElementId, string fromPort, string toElementId, string toPort)
    {
        EnsureNetwork();
        var from = Find(fromElementId);
        var to = Find(toElementId);
        if (from is null || to is null)
        {
            var missing = from is null ? fromElementId : toElementId;
            Report(LadderBuilderDiagnosticCodes.UnknownEndpoint, DiagnosticSeverity.Error,
                $"Edge '{fromElementId}.{fromPort}' -> '{toElementId}.{toPort}' references unknown element '{missing}' in network '{_networkId}'.", missing);
            return this;
        }
        if (!string.Equals(fromPort, LadderElement.OutPort, StringComparison.Ordinal) ||
            !string.Equals(toPort, LadderElement.InPort, StringComparison.Ordinal))
        {
            Report(LadderBuilderDiagnosticCodes.PortNameInvalid, DiagnosticSeverity.Error,
                $"Edge '{fromElementId}.{fromPort}' -> '{toElementId}.{toPort}': the only port names in the IR are '{LadderElement.OutPort}' (source) and '{LadderElement.InPort}' (target).", toElementId);
            return this;
        }
        if (!LadderIrSchema.HasOutPort(from))
        {
            Report(LadderBuilderDiagnosticCodes.PortNotOwnedByElement, DiagnosticSeverity.Error,
                $"Element '{from.Id}' ({LadderIrSchema.KindOf(from)}) has no '{LadderElement.OutPort}' port; coils, timers, counters and data blocks are rung terminals.", from.Id);
            return this;
        }
        if (!LadderIrSchema.HasInPort(to))
        {
            Report(LadderBuilderDiagnosticCodes.PortNotOwnedByElement, DiagnosticSeverity.Error,
                $"Element '{to.Id}' ({LadderIrSchema.KindOf(to)}) has no '{LadderElement.InPort}' port and cannot be driven by a connection.", to.Id);
            return this;
        }
        if (string.Equals(from.Id, to.Id, StringComparison.Ordinal))
        {
            Report(LadderBuilderDiagnosticCodes.SelfReference, DiagnosticSeverity.Error,
                $"Element '{from.Id}' cannot feed itself.", from.Id);
            return this;
        }
        if (HasConnection(from.Id, fromPort, to.Id, toPort))
        {
            Report(LadderBuilderDiagnosticCodes.DuplicateEdge, DiagnosticSeverity.Warning,
                $"Duplicate edge '{from.Id}.{fromPort}' -> '{to.Id}.{toPort}' was ignored.", to.Id);
            return this;
        }

        _connections.Add(new LadderConnection(from.Id, fromPort, to.Id, toPort));
        return this;
    }

    /// <summary>Closes the current network and materialises the immutable <see cref="LadderProgram"/>.</summary>
    public LadderProgram Build()
    {
        if (_branches.Count > 0)
            throw new LadderBuilderException($"{_branches.Count} BeginBranch() call(s) have no matching EndBranch().");
        if (_closedBranch is not null)
        {
            if (_closedBranch.Ends.Count > 0)
                _diagnostics.Add(new LadderDiagnostic(DiagnosticSeverity.Warning, LadderBuilderDiagnosticCodes.BranchGroupWithoutJoin,
                    $"The parallel branch group forked at '{ForkText(_closedBranch)}' was closed but never joined; its paths dangle.", _networkId, _closedBranch.Fork.FirstOrDefault()));
            _closedBranch = null;
        }

        FlushNetwork();
        return new LadderProgram(_programId, _title, _networks.ToArray());
    }

    // ---- internals ------------------------------------------------------------------------------------------------

    private sealed class BranchFrame(List<string> fork)
    {
        public List<string> Fork { get; } = fork;
        public List<string> Ends { get; } = [];
    }

    private static string ForkText(BranchFrame frame) => string.Join(", ", frame.Fork);

    private static string RequireText(string? value, string parameterName, string context)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new LadderBuilderException($"{context} requires a non-empty '{parameterName}'.");
        return value.Trim();
    }

    private void EnsureNetwork()
    {
        if (_networkId is not null) return;
        var n = _networks.Count + 1;
        while (_networks.Any(x => string.Equals(x.Id, $"N{n}", StringComparison.Ordinal))) n++;
        AddNetwork($"N{n}");
    }

    private LadderElement? Find(string id)
        => _index.TryGetValue(id, out var element) ? element : null;

    private bool HasConnection(string fromId, string fromPort, string toId, string toPort)
        => _connections.Any(c => string.Equals(c.FromElementId, fromId, StringComparison.Ordinal)
                                 && string.Equals(c.FromPort, fromPort, StringComparison.Ordinal)
                                 && string.Equals(c.ToElementId, toId, StringComparison.Ordinal)
                                 && string.Equals(c.ToPort, toPort, StringComparison.Ordinal));

    private void Report(string code, DiagnosticSeverity severity, string message, string? elementId)
        => _diagnostics.Add(new LadderDiagnostic(severity, code, message, _networkId, elementId));

    private void AddElement(LadderElement element)
    {
        if (string.IsNullOrWhiteSpace(element.Id))
            throw new LadderBuilderException($"A {LadderIrSchema.KindOf(element)} requires an id.");
        if (!_index.TryAdd(element.Id, element))
            throw new LadderBuilderException($"Duplicate element id '{element.Id}' in network '{_networkId}'.");
        _elements.Add(element);
    }

    /// <summary>Adds an element, wires it from the cursor (or from the pending join of a closed branch group) and moves the cursor.</summary>
    private LadderProgramBuilder Append(LadderElement element)
    {
        EnsureNetwork();
        AddElement(element);

        var sources = _closedBranch is not null ? new List<string>(_closedBranch.Ends) : new List<string>(_cursor);
        _closedBranch = null;

        if (!LadderIrSchema.HasInPort(element))
        {
            _cursor = [];
            return this;
        }

        if (sources.Count == 0) sources.Add(LadderNetwork.LeftRailId);
        foreach (var source in sources)
            if (!HasConnection(source, LadderElement.OutPort, element.Id, LadderElement.InPort))
                _connections.Add(new LadderConnection(source, LadderElement.OutPort, element.Id, LadderElement.InPort));

        _cursor = LadderIrSchema.HasOutPort(element) ? [element.Id] : [];
        return this;
    }

    private void FlushNetwork()
    {
        if (_networkId is null) return;

        // The right rail closes the network; it is never wired (the renderer draws it).
        if (!_index.ContainsKey(LadderNetwork.RightRailId))
            AddElement(new PowerRailRight { Id = LadderNetwork.RightRailId, Comment = "Right power rail" });

        _networks.Add(new LadderNetwork(_networkId, _networkTitle, _networkComment, _elements.ToArray(), _connections.ToArray(), _networkRequirementIds.ToArray()));

        _networkId = null;
        _networkTitle = null;
        _networkComment = null;
        _networkRequirementIds.Clear();
        _elements.Clear();
        _connections.Clear();
        _index.Clear();
        _cursor = [];
        _closedBranch = null;
    }
}
