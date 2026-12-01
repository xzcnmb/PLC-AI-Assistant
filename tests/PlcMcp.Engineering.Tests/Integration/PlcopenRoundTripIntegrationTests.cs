using System.Xml.Linq;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Plcopen;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Tests.Integration;

/// <summary>
/// Writer → reader interoperability tests: a vendor-neutral <see cref="LadderProgram"/> is written as PLCopen TC6_0201
/// LD XML and read straight back, and the results are compared as SEMANTICS AND TOPOLOGY, never by element id or
/// localId. Element ids are re-derived from localIds (<c>X{localId}</c>) and the writer's flat body assigns them in
/// emission order, so id equality is meaningless here; a canonical, id-free signature of the power-flow graph is used
/// instead (node kind + fields + in/out degree + rail feed, plus one entry per directed edge).
/// <para>
/// Legitimate, documented information loss is asserted as such rather than ignored: PLCopen has no network element, so
/// the reader may split independent left-rail branches into separate IR networks (electrically identical); address
/// hints have no PLCopen representation; <see cref="Compare"/> is lowered to a synthesised flag plus a comparison
/// block. Everything else must survive, and anything that cannot survive must be reported as a diagnostic — a silent
/// loss is a defect.
/// </para>
/// Offline only: no IDE, no vendor tool, no device. Nothing here is evidence about how CODESYS/Sysmac would import
/// the file.
/// </summary>
public class PlcopenRoundTripIntegrationTests
{
    private static readonly XNamespace Ns = PlcopenLdWriter.TargetNamespace;
    private static readonly XNamespace Xh = PlcopenLdWriter.XhtmlNamespace;

    // ---- harness ---------------------------------------------------------------------------------------------------

    private static PlcopenWriteOptions Stable() => new()
    {
        CreationDateTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    private static PlcopenWriteResult Write(
        LadderProgram program,
        IReadOnlyList<VariableDefinition>? variables = null,
        PlcopenWriteOptions? options = null)
        => new PlcopenLdWriter().Write(program, variables, options ?? Stable());

    private static PlcopenReadResult RoundTrip(
        LadderProgram program,
        IReadOnlyList<VariableDefinition>? variables = null)
        => new PlcopenLdReader().Read(Write(program, variables).Xml);

    private static PlcopenReadResult Read(string xml, PlcopenReadOptions? options = null)
        => new PlcopenLdReader().Read(xml, options);

    private static string Diags(IEnumerable<LadderDiagnostic> diagnostics) =>
        string.Join(Environment.NewLine, diagnostics.Select(d => $"  {d.Severity} {d.Code} [{d.NetworkId}/{d.ElementId}]: {d.Message}"));

    private static string Describe(IEnumerable<LadderDiagnostic> diagnostics) =>
        diagnostics.Any() ? Environment.NewLine + Diags(diagnostics) : " (no diagnostics)";

    // ---- IR builders -----------------------------------------------------------------------------------------------

    private static LadderProgram Program(params LadderNetwork[] networks) => new("PlcRoundTrip", "W22 round trip", networks);

    private static LadderNetwork Net(string id, string? title, LadderElement[] elements, LadderConnection[] connections, string? comment = null) =>
        new(id, title, comment, [PowerRailLeft.Create(), PowerRailRight.Create(), .. elements], connections, []);

    private static LadderConnection Edge(string from, string to) => new(from, LadderElement.OutPort, to, LadderElement.InPort);

    private static LadderElement NO(string id, string variable) => new NormallyOpenContact { Id = id, Variable = variable };
    private static LadderElement NC(string id, string variable) => new NormallyClosedContact { Id = id, Variable = variable };
    private static LadderElement EdgeUp(string id, string variable) => new PositiveEdgeContact { Id = id, Variable = variable };
    private static LadderElement EdgeDown(string id, string variable) => new NegativeEdgeContact { Id = id, Variable = variable };
    private static LadderElement Coil(string id, string variable) => new OutputCoil { Id = id, Variable = variable };
    private static LadderElement Set(string id, string variable) => new SetCoil { Id = id, Variable = variable };
    private static LadderElement Reset(string id, string variable) => new ResetCoil { Id = id, Variable = variable };
    private static LadderElement Negated(string id, string variable) => new NegatedCoil { Id = id, Variable = variable };

    private static VariableDefinition V(string name, string dataType, VariableKind kind,
        string? initial = null, string? comment = null, string? address = null) =>
        new() { Name = name, DataType = dataType, Kind = kind, InitialValue = initial, Comment = comment, Address = address };

    private static List<VariableDefinition> Booleans() =>
    [
        V("Run", "BOOL", VariableKind.Input),
        V("Start", "BOOL", VariableKind.Input),
        V("Stop", "BOOL", VariableKind.Input),
        V("Ack", "BOOL", VariableKind.Input),
        V("Limit", "BOOL", VariableKind.Input),
        V("Motor", "BOOL", VariableKind.Output),
        V("Fan", "BOOL", VariableKind.Output),
        V("Full", "BOOL", VariableKind.Output),
        V("Lamp", "BOOL", VariableKind.Output),
        V("Count", "DINT", VariableKind.Internal)
    ];

    // ---- id-free canonical signature of a program --------------------------------------------------------------

    /// <summary>Semantic label of one element: kind plus every field that carries meaning after the round trip.</summary>
    private static string Label(LadderElement element) => element switch
    {
        PowerRailLeft => "RAIL_L",
        PowerRailRight => "RAIL_R",
        NormallyOpenContact c => $"NO({c.Variable})",
        NormallyClosedContact c => $"NC({c.Variable})",
        PositiveEdgeContact c => $"P({c.Variable})",
        NegativeEdgeContact c => $"N({c.Variable})",
        OutputCoil c => $"COIL({c.Variable})",
        SetCoil c => $"SET({c.Variable})",
        ResetCoil c => $"RESET({c.Variable})",
        NegatedCoil c => $"NOTCOIL({c.Variable})",
        TimerOn t => $"TON({t.Instance},{t.Preset})",
        TimerOff t => $"TOF({t.Instance},{t.Preset})",
        TimerPulse t => $"TP({t.Instance},{t.Preset})",
        CounterUp c => $"CTU({c.Instance},{c.Preset},R={c.Reset ?? "-"})",
        CounterDown c => $"CTD({c.Instance},{c.Preset},L={c.Load ?? "-"})",
        CounterUpDown c => $"CTUD({c.Instance},{c.Preset},CD={c.CountDown ?? "-"},R={c.Reset ?? "-"},L={c.Load ?? "-"})",
        Compare c => $"CMP({c.Operator},{c.OperandA},{c.OperandB})",
        Move m => $"MOVE({m.Source}->{m.Target})",
        Arithmetic a => $"ARI({a.Operator},{a.OperandA},{a.OperandB}->{a.Target})",
        FunctionBlockCall f => $"FB({f.BlockType},{f.Instance},{string.Join(",", f.Arguments.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value))})",
        RungComment r => $"NOTE({r.Text})",
        _ => element.GetType().Name
    };

    /// <summary>
    /// Id-free canonical form of a whole program: an unordered multiset of node descriptions (semantic label, in/out
    /// degree, whether the left rail feeds it) plus an unordered multiset of directed edges between those nodes. Rails
    /// themselves are collapsed into the <c>rail=</c> flag, so the reader's legitimate network splitting does not
    /// change the signature. Two programs with equal signatures have the same labelled power-flow graph.
    /// </summary>
    private static List<string> Signature(LadderProgram program)
    {
        var nodes = new List<string>();
        var edges = new List<string>();

        foreach (var network in program.Networks)
        {
            var label = network.Elements.ToDictionary(e => e.Id, Label, StringComparer.Ordinal);

            foreach (var element in network.Elements)
            {
                if (element is PowerRailLeft or PowerRailRight) continue;

                var inbound = network.Connections.Count(c => c.ToElementId == element.Id);
                var outbound = network.Connections.Count(c => c.FromElementId == element.Id);
                var railFed = network.Connections.Any(c => c.ToElementId == element.Id && c.FromElementId == LadderNetwork.LeftRailId);
                nodes.Add($"{label[element.Id]}|in={inbound}|out={outbound}|rail={(railFed ? "yes" : "no")}");
            }

            foreach (var connection in network.Connections)
            {
                if (connection.FromElementId is LadderNetwork.LeftRailId or LadderNetwork.RightRailId) continue;
                if (connection.ToElementId is LadderNetwork.RightRailId) continue;
                edges.Add($"{label[connection.FromElementId]} -{connection.FromPort}-> {label[connection.ToElementId]}:{connection.ToPort}");
            }
        }

        nodes.Sort(StringComparer.Ordinal);
        edges.Sort(StringComparer.Ordinal);
        nodes.AddRange(edges);
        return nodes;
    }

    /// <summary>Same program with the comment boxes removed, so the powered graph can be compared on its own.</summary>
    private static LadderProgram PowerGraph(LadderProgram program) => program with
    {
        Networks = program.Networks
            .Select(network => network with { Elements = network.Elements.Where(e => e is not RungComment).ToList() })
            .ToList()
    };

    private static void AssertSameSemantics(LadderProgram original, PlcopenReadResult read)
    {
        Assert.False(read.HasErrors, "the reader reported errors" + Describe(read.Diagnostics));
        Assert.Equal(Signature(original), Signature(read.Program));
    }

    private static LadderNetwork NetworkWith(LadderProgram program, string elementLabel) =>
        program.Networks.Single(n => n.Elements.Any(e => Label(e) == elementLabel));

    private static T Single<T>(LadderProgram program) where T : LadderElement =>
        Assert.IsType<T>(Assert.Single(program.Networks.SelectMany(n => n.Elements).OfType<T>()));

    // ---- 1. contacts and coils -------------------------------------------------------------------------------------

    [Fact]
    public void Round_trips_every_supported_contact_and_coil_variant_in_one_rung()
    {
        // rail → NC(Stop) → |P|(Start) → |N|(Ack) → fork into four coil variants
        var network = Net("N1", "Variants",
        [
            NC("c1", "Stop"), EdgeUp("c2", "Start"), EdgeDown("c3", "Ack"),
            Coil("k1", "Motor"), Set("k2", "Full"), Reset("k3", "Fan"), Negated("k4", "Lamp")
        ],
        [
            Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "c2"), Edge("c2", "c3"),
            Edge("c3", "k1"), Edge("c3", "k2"), Edge("c3", "k3"), Edge("c3", "k4")
        ]);

        var read = RoundTrip(Program(network), Booleans());

        // Same node kinds, fields, degrees and rail feed; same edge multiset (so the fork into four coils survives).
        AssertSameSemantics(Program(network), read);

        var elements = read.Program.Networks.SelectMany(n => n.Elements).ToList();
        Assert.Equal("Stop", Assert.Single(elements.OfType<NormallyClosedContact>()).Variable);
        Assert.Equal("Start", Assert.Single(elements.OfType<PositiveEdgeContact>()).Variable);
        Assert.Equal("Ack", Assert.Single(elements.OfType<NegativeEdgeContact>()).Variable);
        Assert.Equal("Motor", Assert.Single(elements.OfType<OutputCoil>()).Variable);
        Assert.Equal("Full", Assert.Single(elements.OfType<SetCoil>()).Variable);
        Assert.Equal("Fan", Assert.Single(elements.OfType<ResetCoil>()).Variable);
        Assert.Equal("Lamp", Assert.Single(elements.OfType<NegatedCoil>()).Variable);

        // A negated contact must not come back as a negated coil (and vice versa) and no variant may be flattish.
        Assert.Empty(elements.OfType<NormallyOpenContact>());
        var ackNetwork = NetworkWith(read.Program, "N(Ack)");
        var ack = ackNetwork.Elements.Single(e => Label(e) == "N(Ack)");
        Assert.Equal(4, ackNetwork.Connections.Count(c => c.FromElementId == ack.Id));
    }

    // ---- 2. parallel branches (fork + join inside one rung) -------------------------------------------------------

    [Fact]
    public void Round_trips_parallel_branches_without_losing_fork_or_join_semantics()
    {
        //        ┌─ NC(Stop) ─┐
        // rail ─ NO(Run) ────┴────────── COIL(Motor)     (both branches join into the coil)
        var network = Net("N1", "Seal-in",
        [
            NO("c1", "Run"), NC("c2", "Stop"), EdgeUp("c3", "Ack"), Coil("k1", "Motor")
        ],
        [
            Edge(LadderNetwork.LeftRailId, "c1"),
            Edge("c1", "c2"), Edge("c1", "c3"),
            Edge("c2", "k1"), Edge("c3", "k1")
        ]);

        var read = RoundTrip(Program(network), Booleans());
        AssertSameSemantics(Program(network), read);

        // One rung stays one IR network, and the join is two inbound edges on the same coil.
        var only = Assert.Single(read.Program.Networks);
        var coil = Assert.Single(only.Elements.OfType<OutputCoil>());
        var inbound = only.Connections.Where(c => c.ToElementId == coil.Id).ToList();
        Assert.Equal(2, inbound.Count);
        Assert.All(inbound, c => Assert.Equal(LadderElement.InPort, c.ToPort));
        Assert.Equal(
            ["NC(Stop)", "P(Ack)"],
            inbound.Select(c => Label(only.Elements.Single(e => e.Id == c.FromElementId))).OrderBy(x => x, StringComparer.Ordinal).ToArray());
    }

    // ---- 3. legitimate network flattening --------------------------------------------------------------------------

    [Fact]
    public void Splits_independent_rail_branches_into_separate_networks_without_changing_electrical_semantics()
    {
        // Two branches wired straight off the shared left rail: one IR network, two rungs electrically.
        var network = Net("N1", "Two independent branches",
        [
            NO("c1", "Run"), Coil("k1", "Motor"),
            NO("c2", "Start"), Coil("k2", "Fan")
        ],
        [
            Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "k1"),
            Edge(LadderNetwork.LeftRailId, "c2"), Edge("c2", "k2")
        ]);

        var write = Write(Program(network), Booleans());
        Assert.False(write.HasErrors, "writer reported errors" + Describe(write.Diagnostics));

        var read = Read(write.Xml);
        Assert.False(read.HasErrors, "reader reported errors" + Describe(read.Diagnostics));

        // Documented and electrically identical: the flat PLCopen body cannot express the network grouping, so the
        // reader cuts it into one IR network per independent branch.
        var splitErrors = read.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(2, read.Program.Networks.Count);
        Assert.Equal(0, splitErrors); // the split itself is never a defect

        // Semantics are unchanged by the split: same nodes, same rail feed, same edges.
        Assert.Equal(Signature(Program(network)), Signature(read.Program));
        // Each branch keeps exactly one outgoing edge to its coil, so the split did not rewire anything.
        foreach (var contact in read.Program.Networks.SelectMany(n => n.Elements).OfType<NormallyOpenContact>())
        {
            var branch = read.Program.Networks.Single(n => n.Elements.Any(e => e.Id == contact.Id));
            Assert.Single(branch.Connections, c => c.FromElementId == contact.Id);
        }

        // The IR companion diagnostics are informational only.
        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeSharedRails && d.Severity == DiagnosticSeverity.Info);
    }

    // ---- 4. timers and counters: port semantics --------------------------------------------------------------------

    [Fact]
    public void Round_trips_timer_presets_and_counter_entry_and_extended_port_semantics()
    {
        var program = Program(
            Net("N1", "TON", [NO("r1", "Run"), new TimerOn { Id = "t1", Instance = "T1", Preset = "T#3s" }],
                [Edge(LadderNetwork.LeftRailId, "r1"), Edge("r1", "t1")]),
            Net("N2", "TOF", [NO("r2", "Run"), new TimerOff { Id = "t2", Instance = "T2", Preset = "T#5s" }],
                [Edge(LadderNetwork.LeftRailId, "r2"), Edge("r2", "t2")]),
            Net("N3", "TP", [NO("r3", "Run"), new TimerPulse { Id = "t3", Instance = "T3", Preset = "T#100ms" }],
                [Edge(LadderNetwork.LeftRailId, "r3"), Edge("r3", "t3")]),
            Net("N4", "CTU", [NO("s1", "Start"), new CounterUp { Id = "c1", Instance = "C1", Preset = "3", Reset = "Stop" }],
                [Edge(LadderNetwork.LeftRailId, "s1"), Edge("s1", "c1")]),
            Net("N5", "CTD", [NO("a1", "Ack"), new CounterDown { Id = "c2", Instance = "C2", Preset = "5", Load = "Limit" }],
                [Edge(LadderNetwork.LeftRailId, "a1"), Edge("a1", "c2")]),
            Net("N6", "CTUD",
                [NO("s2", "Start"), new CounterUpDown { Id = "c3", Instance = "C3", Preset = "10", CountDown = "Limit", Reset = "Stop", Load = "Ack" }],
                [Edge(LadderNetwork.LeftRailId, "s2"), Edge("s2", "c3")]));

        // The instance variables are NOT declared: the writer synthesises them, the reader must hand them back as
        // Instance variables of the standard FB type.
        var write = Write(program, Booleans());
        Assert.False(write.HasErrors, "writer reported errors" + Describe(write.Diagnostics));
        Assert.Equal(6, write.Diagnostics.Count(d => d.Code == "BD-PLCOPEN-008" && d.Severity == DiagnosticSeverity.Info));

        var read = Read(write.Xml);
        AssertSameSemantics(program, read);

        // Presets and the optional entry/control expressions survive with their exact semantics.
        var elements = read.Program.Networks.SelectMany(n => n.Elements).ToList();
        Assert.Equal("T#3s", Assert.Single(elements.OfType<TimerOn>()).Preset);
        Assert.Equal("T#5s", Assert.Single(elements.OfType<TimerOff>()).Preset);
        Assert.Equal("T#100ms", Assert.Single(elements.OfType<TimerPulse>()).Preset);

        var ctu = Assert.Single(elements.OfType<CounterUp>());
        Assert.Equal(("C1", "3", "Stop"), (ctu.Instance, ctu.Preset, ctu.Reset!));
        var ctd = Assert.Single(elements.OfType<CounterDown>());
        Assert.Equal(("C2", "5", "Limit"), (ctd.Instance, ctd.Preset, ctd.Load!));
        var ctud = Assert.Single(elements.OfType<CounterUpDown>());
        Assert.Equal(("C3", "10", "Limit", "Stop", "Ack"),
            (ctud.Instance, ctud.Preset, ctud.CountDown!, ctud.Reset!, ctud.Load!));

        // The natural boolean entry pin is the only power input: exactly one inbound edge, from the rung contact.
        foreach (var block in elements.Where(e => e is TimerOn or TimerOff or TimerPulse or CounterUp or CounterDown or CounterUpDown))
        {
            var network = read.Program.Networks.Single(n => n.Elements.Any(e => e.Id == block.Id));
            var inbound = network.Connections.Where(c => c.ToElementId == block.Id).ToList();
            Assert.Single(inbound);
            Assert.IsType<NormallyOpenContact>(
                network.Elements.Single(e => e.Id == inbound[0].FromElementId));
            Assert.DoesNotContain(network.Connections, c => c.FromElementId == block.Id); // blocks are rung terminals
        }

        // Q/ET/CV/QU/QD output pins must not be materialised as phantom IR elements or variables.
        Assert.DoesNotContain(elements, e => e.Variable is not null and not "" && e is not (NormallyOpenContact or NormallyClosedContact));

        var byName = read.InterfaceVariables.ToDictionary(v => v.Name, StringComparer.Ordinal);
        Assert.Equal(("TON", VariableKind.Instance), (byName["T1"].DataType, byName["T1"].Kind));
        Assert.Equal(("TOF", VariableKind.Instance), (byName["T2"].DataType, byName["T2"].Kind));
        Assert.Equal(("TP", VariableKind.Instance), (byName["T3"].DataType, byName["T3"].Kind));
        Assert.Equal(("CTU", VariableKind.Instance), (byName["C1"].DataType, byName["C1"].Kind));
        Assert.Equal(("CTD", VariableKind.Instance), (byName["C2"].DataType, byName["C2"].Kind));
        Assert.Equal(("CTUD", VariableKind.Instance), (byName["C3"].DataType, byName["C3"].Kind));
    }

    // ---- 5. variable table -----------------------------------------------------------------------------------------

    [Fact]
    public void Round_trips_the_variable_table_and_reports_the_documented_address_loss()
    {
        var variables = new List<VariableDefinition>
        {
            V("Start", "BOOL", VariableKind.Input, comment: "cycle start"),
            V("Sensor", "BOOL", VariableKind.Input, address: "%I0.0"),
            V("Motor", "BOOL", VariableKind.Output, initial: "false"),
            V("Count", "DINT", VariableKind.Internal, initial: "0"),
            V("Message", "STRING[80]", VariableKind.Internal),
            V("Speed", "INT", VariableKind.Constant, "1500", comment: "rated speed"),
            V("T1", "TON", VariableKind.Instance, comment: "fan timer"),
            V("RS1", "RS", VariableKind.Instance)
        };

        var program = Program(Net("N1", null, [NO("c1", "Start"), Coil("k1", "Motor")],
            [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "k1")]));

        var write = Write(program, variables);
        Assert.False(write.HasErrors, "writer reported errors" + Describe(write.Diagnostics));

        var read = Read(write.Xml);
        Assert.False(read.HasErrors, "reader reported errors" + Describe(read.Diagnostics));

        static (string, string, VariableKind, string?, string?) Key(VariableDefinition v) =>
            (v.Name, v.DataType, v.Kind, v.InitialValue, v.Comment);

        // Every semantic field of the variable table survives, order-insensitively and without duplicates.
        Assert.Equal(
            variables.Select(Key).OrderBy(k => k.Item1, StringComparer.Ordinal).ToList(),
            read.InterfaceVariables.Select(Key).OrderBy(k => k.Item1, StringComparer.Ordinal).ToList());

        // Address hints have no PLCopen representation; the writer documents that they are skipped. That loss is
        // expected, but it must stay the ONLY loss.
        Assert.All(read.InterfaceVariables, v => Assert.Null(v.Address));
        Assert.Contains(variables, v => v.Address is not null);
    }

    // ---- 6. comments -------------------------------------------------------------------------------------------------

    [Fact]
    public void Round_trips_network_titles_and_rung_comments_with_their_own_network()
    {
        var first = Net("N1", "Rung one", [NO("c1", "Run"), Coil("k1", "Motor"),
                new RungComment { Id = "rc1", Text = "first rung note" }],
            [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "k1")]);

        var second = Net("N2", "Rung two", [NO("c2", "Start"), Coil("k2", "Fan")],
            [Edge(LadderNetwork.LeftRailId, "c2"), Edge("c2", "k2")]);

        var read = RoundTrip(Program(first, second), Booleans());
        Assert.False(read.HasErrors, "reader reported errors" + Describe(read.Diagnostics));

        // Comments carry no power flow, so the powered part of both rungs must survive unchanged...
        Assert.Equal(Signature(PowerGraph(Program(first, second))), Signature(PowerGraph(read.Program)));

        var one = NetworkWith(read.Program, "COIL(Motor)");
        var two = NetworkWith(read.Program, "COIL(Fan)");

        // ...and each comment box must stay with the rung it annotates.
        // KNOWN DEFECT (reported to the parent): the reader attaches a box to the first network whose topmost element
        // is BELOW the box (header-above-rung convention), while the writer places that network's rung comments BELOW
        // the rung. In a multi-network document the note is therefore attached to the NEXT network, where it becomes
        // that network's Title and pushes the real title into a RungComment element. No diagnostic is emitted (not
        // even BD-PLCOPEN-107), so the misattribution is silent.
        Assert.True(one.Elements.OfType<RungComment>().Any(r => r.Text == "first rung note"),
            "The rung comment of network 1 did not stay with its own network. Network 1: " + Summary(one)
            + "; network 2: " + Summary(two) + ".");

        Assert.Equal("Rung one", one.Title);
        Assert.Null(one.Comment);
        Assert.Equal("Rung two", two.Title);
        Assert.Null(two.Comment);
        Assert.Empty(two.Elements.OfType<RungComment>());
    }

    private static string Summary(LadderNetwork network) =>
        $"title='{network.Title ?? "-"}', comment='{network.Comment ?? "-"}', notes=[{string.Join(", ", network.Elements.OfType<RungComment>().Select(r => r.Text))}]";

    [Fact]
    public void Round_trips_a_network_title_and_comment_joined_into_one_box()
    {
        var network = Net("N1", "Conveyor", [NO("c1", "Run"), Coil("k1", "Motor")],
            [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "k1")],
            comment: "starts the conveyor");

        var read = RoundTrip(Program(network), Booleans());
        Assert.False(read.HasErrors, "reader reported errors" + Describe(read.Diagnostics));

        var only = Assert.Single(read.Program.Networks);
        Assert.Equal("Conveyor", only.Title);
        Assert.Equal("starts the conveyor", only.Comment);
        Assert.Empty(only.Elements.OfType<RungComment>());
    }

    // ---- 7. Compare lowering round trip -----------------------------------------------------------------------------

    [Fact]
    public void Round_trips_compare_through_its_synthesised_flag_and_hides_the_flag()
    {
        var network = Net("N1", "Over limit",
        [
            NO("c1", "Run"),
            new Compare { Id = "cmp", Operator = "GE", OperandA = "Count", OperandB = "Limit" },
            Coil("k1", "Motor")
        ],
        [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "cmp"), Edge("cmp", "k1")]);

        var write = Write(Program(network), Booleans());
        Assert.False(write.HasErrors, "writer reported errors" + Describe(write.Diagnostics));

        var flag = Assert.Single(write.InterfaceVariables, v => v.Name.StartsWith("PLCmcp_Cmp_", StringComparison.Ordinal));
        Assert.Contains(write.Diagnostics, d => d.Code == "BD-PLCOPEN-005" && d.Severity == DiagnosticSeverity.Info);

        var read = Read(write.Xml);
        AssertSameSemantics(Program(network), read);

        var compare = Assert.Single(read.Program.Networks.SelectMany(n => n.Elements).OfType<Compare>());
        Assert.Equal(("GE", "Count", "Limit"), (compare.Operator, compare.OperandA, compare.OperandB));

        // The lowering is reversible: the synthetic flag is not a user variable and must not leak into the interface.
        Assert.DoesNotContain(read.InterfaceVariables, v => v.Name == flag.Name);
        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeCompareFolded && d.Severity == DiagnosticSeverity.Info);
        Assert.DoesNotContain(read.Program.Networks.SelectMany(n => n.Elements),
            e => e.Variable is not null && e.Variable.StartsWith("PLCmcp_Cmp_", StringComparison.Ordinal));
    }

    // ---- 8. data blocks and FB calls ---------------------------------------------------------------------------------

    [Fact]
    public void Round_trips_move_arithmetic_and_function_block_arguments()
    {
        var program = Program(
            Net("N1", "Move", [NO("r1", "Run"), new Move { Id = "mv", Source = "0", Target = "Count" }],
                [Edge(LadderNetwork.LeftRailId, "r1"), Edge("r1", "mv")]),
            Net("N2", "Add", [NO("r2", "Run"), new Arithmetic { Id = "add", Operator = "ADD", OperandA = "Count", OperandB = "1", Target = "Count" }],
                [Edge(LadderNetwork.LeftRailId, "r2"), Edge("r2", "add")]),
            Net("N3", "FB call", [NO("r3", "Run"), new FunctionBlockCall
                {
                    Id = "fb", BlockType = "RS", Instance = "RS1",
                    Arguments = new Dictionary<string, string> { ["S"] = "Start", ["R1"] = "Stop" }
                }],
                [Edge(LadderNetwork.LeftRailId, "r3"), Edge("r3", "fb")]));

        var read = RoundTrip(program, Booleans());
        AssertSameSemantics(program, read);

        var move = Single<Move>(read.Program);
        Assert.Equal(("0", "Count"), (move.Source, move.Target));
        var arithmetic = Single<Arithmetic>(read.Program);
        Assert.Equal(("ADD", "Count", "1", "Count"), (arithmetic.Operator, arithmetic.OperandA, arithmetic.OperandB, arithmetic.Target));
        var call = Single<FunctionBlockCall>(read.Program);
        Assert.Equal(("RS", "RS1"), (call.BlockType, call.Instance));
        Assert.Equal(new[] { "R1=Stop", "S=Start" },
            call.Arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => a.Key + "=" + a.Value).ToArray());
    }

    // ---- 9. diagnosed lossy lowering ---------------------------------------------------------------------------------

    [Fact]
    public void Diagnoses_a_power_edge_the_ir_cannot_express_instead_of_dropping_it_silently()
    {
        // IR blocks are rung terminals (In only), so Out-of-timer → coil has no representation in the written body.
        var network = Net("N1", "Timer feeds a coil",
        [
            NO("c1", "Run"),
            new TimerOn { Id = "t1", Instance = "T1", Preset = "T#3s" },
            Coil("k1", "Fan")
        ],
        [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "t1"), Edge("t1", "k1")]);

        var write = Write(Program(network), Booleans());

        // The writer must diagnose it (never drop it silently)...
        var warning = Assert.Single(write.Diagnostics, d => d.Code == "BD-PLCOPEN-003");
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("t1", warning.Message);

        // ...and the reader must not invent the edge back, nor report an error for the resulting unfed coil.
        var read = Read(write.Xml);
        Assert.False(read.HasErrors, "reader reported errors" + Describe(read.Diagnostics));
        var timer = Single<TimerOn>(read.Program);
        Assert.DoesNotContain(read.Program.Networks.SelectMany(n => n.Connections), c => c.FromElementId == timer.Id);
        var coil = Single<OutputCoil>(read.Program);
        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeUnfedElement && d.ElementId == coil.Id);
    }

    // ---- 10. stability across a second write/read cycle --------------------------------------------------------------

    [Fact]
    public void Write_read_write_read_is_semantically_stable()
    {
        var program = Program(
            Net("N1", "Branches",
                [NO("c1", "Run"), NC("c2", "Stop"), Coil("k1", "Motor"), Set("k2", "Full")],
                [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "c2"), Edge("c2", "k1"), Edge("c1", "k2")]),
            Net("N2", "Timer", [NO("c3", "Run"), new TimerOn { Id = "t1", Instance = "T1", Preset = "T#3s" }],
                [Edge(LadderNetwork.LeftRailId, "c3"), Edge("c3", "t1")]),
            Net("N3", "Compare",
                [NO("c4", "Run"), new Compare { Id = "cmp", Operator = "LT", OperandA = "Count", OperandB = "Limit" }, Coil("k3", "Lamp")],
                [Edge(LadderNetwork.LeftRailId, "c4"), Edge("c4", "cmp"), Edge("cmp", "k3")]));

        var first = RoundTrip(program, Booleans());
        Assert.False(first.HasErrors, "first read reported errors" + Describe(first.Diagnostics));

        // Second cycle starts from the READ program and its interface, exactly as a caller would.
        var secondWrite = Write(first.Program, first.InterfaceVariables);
        Assert.False(secondWrite.HasErrors, "second write reported errors" + Describe(secondWrite.Diagnostics));

        var second = Read(secondWrite.Xml);
        Assert.False(second.HasErrors, "second read reported errors" + Describe(second.Diagnostics));

        Assert.Equal(Signature(first.Program), Signature(second.Program));
        Assert.Equal(
            first.InterfaceVariables.Select(v => $"{v.Name}|{v.DataType}|{v.Kind}|{v.InitialValue}|{v.Comment}").OrderBy(x => x, StringComparer.Ordinal).ToList(),
            second.InterfaceVariables.Select(v => $"{v.Name}|{v.DataType}|{v.Kind}|{v.InitialValue}|{v.Comment}").OrderBy(x => x, StringComparer.Ordinal).ToList());

        // No compare flag may accumulate across cycles.
        Assert.DoesNotContain(second.InterfaceVariables, v => v.Name.StartsWith("PLCmcp_Cmp_", StringComparison.Ordinal));
        Assert.Single(second.Program.Networks.SelectMany(n => n.Elements).OfType<Compare>());
    }

    // ---- 11. malformed documents -----------------------------------------------------------------------------------

    private static string Crafted(string body) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <project xmlns="{PlcopenLdWriter.TargetNamespace}" xmlns:xhtml="{PlcopenLdWriter.XhtmlNamespace}">
          <contentHeader name="Crafted" />
          <types>
            <dataTypes />
            <pous>
              <pou name="Main" pouType="program">
                <body>
                  <LD>
        {body}
                  </LD>
                </body>
              </pou>
            </pous>
          </types>
        </project>
        """;

    private static string LeftRail() => """<leftPowerRail localId="0"><position x="40" y="40" /><connectionPointOut /></leftPowerRail>""";

    private static string RightRail() => """<rightPowerRail localId="2147483647"><position x="400" y="40" /><connectionPointIn /></rightPowerRail>""";

    public static IEnumerable<object[]> MalformedDocuments()
    {
        yield return ["truncated writer output", "<project><types><pous><pou name=\"Main\">", true, PlcopenLdReader.CodeMalformedDocument];
        yield return ["root is not project", "<html xmlns=\"http://www.w3.org/1999/xhtml\"><body /></html>", true, PlcopenLdReader.CodeMalformedDocument];
        yield return ["no types/pous section", $"<project xmlns=\"{PlcopenLdWriter.TargetNamespace}\"><contentHeader name=\"X\" /></project>", true, PlcopenLdReader.CodeMalformedDocument];
        yield return ["pou without LD body",
            $"<project xmlns=\"{PlcopenLdWriter.TargetNamespace}\"><types><dataTypes /><pous><pou name=\"Main\" pouType=\"program\" /></pous></types></project>",
            true, PlcopenLdReader.CodePouWithoutLdBody];
        yield return ["element without localId",
            Crafted("""<contact><position x="80" y="40" /><connectionPointIn /><connectionPointOut /><variable>Start</variable></contact>"""),
            true, PlcopenLdReader.CodeMissingLocalId];
        yield return ["contact without variable",
            Crafted($"{LeftRail()}<contact localId=\"1\"><position x=\"80\" y=\"40\" /><connectionPointIn><connection refLocalId=\"0\" /></connectionPointIn><connectionPointOut /></contact>{RightRail()}"),
            true, PlcopenLdReader.CodeVariableMissing];
        yield return ["connection to an unknown localId",
            Crafted($"{LeftRail()}<contact localId=\"1\"><position x=\"80\" y=\"40\" /><connectionPointIn><connection refLocalId=\"99\" /></connectionPointIn><connectionPointOut /><variable>Start</variable></contact>{RightRail()}"),
            false, PlcopenLdReader.CodeUnknownReference];
        yield return ["duplicate localId",
            Crafted($"{LeftRail()}<contact localId=\"1\"><position x=\"80\" y=\"40\" /><connectionPointIn><connection refLocalId=\"0\" /></connectionPointIn><connectionPointOut /><variable>Start</variable></contact><contact localId=\"1\"><position x=\"80\" y=\"80\" /><connectionPointIn /><connectionPointOut /><variable>Stop</variable></contact>{RightRail()}"),
            false, PlcopenLdReader.CodeDuplicateLocalId];
        yield return ["LD element this reader does not handle",
            Crafted($"{LeftRail()}<jump localId=\"1\" label=\"done\" />{RightRail()}"),
            false, PlcopenLdReader.CodeUnknownElement];
    }

    [Theory]
    [MemberData(nameof(MalformedDocuments))]
    public void Diagnoses_malformed_documents(string scenario, string xml, bool expectError, string expectedCode)
    {
        var read = Read(xml);

        Assert.True(
            read.Diagnostics.Any(d => d.Code == expectedCode),
            $"{scenario}: expected {expectedCode}, got{Describe(read.Diagnostics)}");
        Assert.Equal(expectError, read.HasErrors);
    }

    [Fact]
    public void Reading_a_writer_document_with_a_deleted_connection_still_returns_the_rest_of_the_rung()
    {
        // Corrupt a real writer document the way a broken exporter would: drop one <connection>.
        var program = Program(Net("N1", null, [NO("c1", "Run"), NC("c2", "Stop"), Coil("k1", "Motor")],
            [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "c2"), Edge("c2", "k1")]));

        var write = Write(program, Booleans());
        Assert.False(write.HasErrors, "writer reported errors" + Describe(write.Diagnostics));

        var document = XDocument.Parse(write.Xml);
        var stop = document.Descendants(Ns + "contact").Single(c => (string?)c.Element(Ns + "variable") == "Stop");
        stop.Element(Ns + "connectionPointIn")!.Elements(Ns + "connection").Remove();

        var read = Read(document.ToString(SaveOptions.DisableFormatting));

        // An unfed element is a warning, not a silent success and not an error: the rest of the rung is readable.
        Assert.False(read.HasErrors, "reader reported errors" + Describe(read.Diagnostics));
        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeUnfedElement);
        Assert.Equal(3, read.Program.Networks.SelectMany(n => n.Elements).Count(e => e is not (PowerRailLeft or PowerRailRight)));
        Assert.Equal("Stop", Assert.Single(read.Program.Networks.SelectMany(n => n.Elements).OfType<NormallyClosedContact>()).Variable);
    }

    [Fact]
    public void Selects_the_requested_pou_and_reports_a_missing_one()
    {
        var program = Program(Net("N1", "Main rung", [NO("c1", "Run"), Coil("k1", "Motor")],
            [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "k1")]));

        var write = Write(program, Booleans(), Stable() with { PouName = "Logic" });
        Assert.False(write.HasErrors, "writer reported errors" + Describe(write.Diagnostics));

        var byName = Read(write.Xml, new PlcopenReadOptions { PouName = "Logic" });
        Assert.False(byName.HasErrors, "reader reported errors" + Describe(byName.Diagnostics));
        Assert.Equal("Logic", byName.PouName);
        Assert.Single(byName.Program.Networks.SelectMany(n => n.Elements).OfType<OutputCoil>());

        var missing = Read(write.Xml, new PlcopenReadOptions { PouName = "Absent" });
        Assert.True(missing.HasErrors);
        Assert.Contains(missing.Diagnostics, d => d.Code == PlcopenLdReader.CodePouNotFound && d.Severity == DiagnosticSeverity.Error);
        Assert.Empty(missing.Program.Networks);
    }
}
