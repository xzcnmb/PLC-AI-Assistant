using System.Xml.Linq;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Plcopen;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Tests.Plcopen;

/// <summary>
/// Contract tests of the PLCopen TC6_0201 LD reader, which reverses <see cref="PlcopenLdWriter"/>: every feature the
/// writer emits is written, read back and asserted field by field. Handcrafted documents cover the <c>BD-PLCOPEN-1xx</c>
/// diagnostics (the reader's own range, never the writer's <c>001..009</c>).
/// </summary>
public class PlcopenLdReaderTests
{
    private static readonly XNamespace Ns = PlcopenLdWriter.TargetNamespace;
    private static readonly XNamespace Xh = PlcopenLdWriter.XhtmlNamespace;

    private static PlcopenWriteOptions Stable() => new()
    {
        CreationDateTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    private static PlcopenReadResult RoundTrip(
        LadderProgram program,
        IReadOnlyList<VariableDefinition>? variables = null,
        PlcopenReadOptions? readOptions = null)
    {
        var xml = new PlcopenLdWriter().Write(program, variables, Stable()).Xml;
        return new PlcopenLdReader().Read(xml, readOptions);
    }

    // ---- program builders ----------------------------------------------------------------------------------------

    private static LadderElement Contact(string id, string variable) => new NormallyOpenContact { Id = id, Variable = variable };
    private static LadderElement NcContact(string id, string variable) => new NormallyClosedContact { Id = id, Variable = variable };
    private static LadderElement PContact(string id, string variable) => new PositiveEdgeContact { Id = id, Variable = variable };
    private static LadderElement NContact(string id, string variable) => new NegativeEdgeContact { Id = id, Variable = variable };
    private static LadderElement Coil(string id, string variable) => new OutputCoil { Id = id, Variable = variable };
    private static LadderConnection Edge(string from, string to) => new(from, LadderElement.OutPort, to, LadderElement.InPort);

    /// <summary>One single-rung network: rail → elements[0] → elements[1] → … (the last element is the rung terminal).</summary>
    private static LadderNetwork Chain(string id, string? title, params LadderElement[] elements)
    {
        var all = new List<LadderElement> { PowerRailLeft.Create(), PowerRailRight.Create() };
        all.AddRange(elements);

        var connections = new List<LadderConnection>();
        var previous = LadderNetwork.LeftRailId;
        foreach (var element in elements)
        {
            connections.Add(Edge(previous, element.Id));
            previous = element.Id;
        }

        return new LadderNetwork(id, title, null, all, connections, []);
    }

    private static LadderProgram Program(params LadderNetwork[] networks) => new("PlcDemo", "PLCmcp sample", networks);

    private static VariableDefinition V(string name, string dataType, VariableKind kind, string? initial = null, string? comment = null)
        => new() { Name = name, DataType = dataType, Kind = kind, InitialValue = initial, Comment = comment };

    private static List<LadderElement> WithoutRails(LadderNetwork network) => network.Elements.Where(e => e is not (PowerRailLeft or PowerRailRight)).ToList();

    // ---- element description used for the whole-program inversion check -------------------------------------------

    private static List<string> Describe(LadderProgram program)
    {
        var lines = new List<string>();
        foreach (var network in program.Networks)
        {
            var index = network.Elements.Select((element, position) => (element.Id, position))
                .ToDictionary(pair => pair.Id, pair => pair.position);
            lines.Add($"network title={network.Title ?? "-"} comment={network.Comment ?? "-"}");
            foreach (var element in network.Elements) lines.Add("  element " + Describe(element));
            foreach (var connection in network.Connections)
                lines.Add($"  edge {index[connection.FromElementId]}:{connection.FromPort} -> {index[connection.ToElementId]}:{connection.ToPort}");
        }

        return lines;
    }

    private static string Describe(LadderElement element) => element switch
    {
        PowerRailLeft => "PowerRailLeft",
        PowerRailRight => "PowerRailRight",
        NormallyOpenContact c => $"NO {c.Variable}",
        NormallyClosedContact c => $"NC {c.Variable}",
        PositiveEdgeContact c => $"P {c.Variable}",
        NegativeEdgeContact c => $"N {c.Variable}",
        OutputCoil c => $"Coil {c.Variable}",
        SetCoil c => $"Set {c.Variable}",
        ResetCoil c => $"Reset {c.Variable}",
        NegatedCoil c => $"Negated {c.Variable}",
        TimerOn t => $"TON {t.Instance} {t.Preset}",
        TimerOff t => $"TOF {t.Instance} {t.Preset}",
        TimerPulse t => $"TP {t.Instance} {t.Preset}",
        CounterUp c => $"CTU {c.Instance} {c.Preset} reset={c.Reset ?? "-"}",
        CounterDown c => $"CTD {c.Instance} {c.Preset} load={c.Load ?? "-"}",
        CounterUpDown c => $"CTUD {c.Instance} {c.Preset} cd={c.CountDown ?? "-"} reset={c.Reset ?? "-"} load={c.Load ?? "-"}",
        Compare c => $"CMP {c.Operator} {c.OperandA} {c.OperandB}",
        Move m => $"MOVE {m.Source} -> {m.Target}",
        Arithmetic a => $"ARI {a.Operator} {a.OperandA} {a.OperandB} -> {a.Target}",
        FunctionBlockCall f => $"FB {f.BlockType} {f.Instance} [{string.Join(",", f.Arguments.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => a.Key + "=" + a.Value))}]",
        RungComment r => $"NOTE {r.Text}",
        _ => element.GetType().Name
    };

    // ---- 1. contacts ---------------------------------------------------------------------------------------------

    [Fact]
    public void Round_trips_normally_open_and_closed_contacts()
    {
        var program = Program(Chain("N1", null, Contact("c1", "Start"), NcContact("c2", "Stop"), Coil("m", "Motor")));
        var read = RoundTrip(program);

        Assert.False(read.HasErrors);
        var network = Assert.Single(read.Program.Networks);

        // Both rails are re-materialised in every IR network; the writer's POU-wide rails are shared.
        Assert.Collection(network.Elements.Take(2),
            e => Assert.Equal(LadderNetwork.LeftRailId, e.Id),
            e => Assert.Equal(LadderNetwork.RightRailId, e.Id));

        var elements = WithoutRails(network);
        Assert.Equal(3, elements.Count);

        var normallyOpen = Assert.IsType<NormallyOpenContact>(elements[0]);
        Assert.Equal("Start", normallyOpen.Variable);
        var normallyClosed = Assert.IsType<NormallyClosedContact>(elements[1]);
        Assert.Equal("Stop", normallyClosed.Variable);
        var coil = Assert.IsType<OutputCoil>(elements[2]);
        Assert.Equal("Motor", coil.Variable);

        // Wire: rail → c1 → c2 → coil, ids are assigned from the source localIds.
        Assert.Equal(new[] { "X1", "X2", "X3" }, elements.Select(e => e.Id));
        Assert.Equal([LadderNetwork.LeftRailId, "X1", "X2"], network.Connections.Select(c => c.FromElementId));
        Assert.Equal(new[] { "X1", "X2", "X3" }, network.Connections.Select(c => c.ToElementId));
        Assert.All(network.Connections, c =>
        {
            Assert.Equal(LadderElement.OutPort, c.FromPort);
            Assert.Equal(LadderElement.InPort, c.ToPort);
        });
    }

    [Fact]
    public void Round_trips_edge_contacts()
    {
        var program = Program(Chain("N1", null, PContact("p1", "Start"), NContact("n1", "Stop"), Coil("m", "Motor")));
        var elements = WithoutRails(Assert.Single(RoundTrip(program).Program.Networks));

        Assert.Equal("Start", Assert.IsType<PositiveEdgeContact>(elements[0]).Variable);
        Assert.Equal("Stop", Assert.IsType<NegativeEdgeContact>(elements[1]).Variable);
    }

    [Fact]
    public void Round_trips_every_coil_form()
    {
        var program = Program(
            Chain("N1", null, Coil("c1", "Motor")),
            Chain("N2", null, new SetCoil { Id = "c2", Variable = "Full" }),
            Chain("N3", null, new ResetCoil { Id = "c3", Variable = "Fault" }),
            Chain("N4", null, new NegatedCoil { Id = "c4", Variable = "Lamp" }));

        var networks = RoundTrip(program).Program.Networks;
        Assert.Equal(4, networks.Count);

        Assert.Equal("Motor", Assert.IsType<OutputCoil>(WithoutRails(networks[0]).Single()).Variable);
        Assert.Equal("Full", Assert.IsType<SetCoil>(WithoutRails(networks[1]).Single()).Variable);
        Assert.Equal("Fault", Assert.IsType<ResetCoil>(WithoutRails(networks[2]).Single()).Variable);
        Assert.Equal("Lamp", Assert.IsType<NegatedCoil>(WithoutRails(networks[3]).Single()).Variable);
    }

    // ---- 2. timers and counters ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("TON")]
    [InlineData("TOF")]
    [InlineData("TP")]
    public void Round_trips_timers_with_instance_and_preset(string kind)
    {
        LadderElement timer = kind switch
        {
            "TOF" => new TimerOff { Id = "t1", Instance = "T1", Preset = "T#5s" },
            "TP" => new TimerPulse { Id = "t1", Instance = "T1", Preset = "T#100ms" },
            _ => new TimerOn { Id = "t1", Instance = "T1", Preset = "T#3s" }
        };

        var program = Program(Chain("N1", null, Contact("c1", "Start"), timer));
        var elements = WithoutRails(Assert.Single(RoundTrip(program).Program.Networks));

        Assert.Equal("Start", Assert.IsType<NormallyOpenContact>(elements[0]).Variable);
        switch (elements[1])
        {
            case TimerOn on:
                Assert.Equal("TON", kind);
                Assert.Equal("T1", on.Instance);
                Assert.Equal("T#3s", on.Preset);
                break;
            case TimerOff off:
                Assert.Equal("TOF", kind);
                Assert.Equal("T1", off.Instance);
                Assert.Equal("T#5s", off.Preset);
                break;
            case TimerPulse pulse:
                Assert.Equal("TP", kind);
                Assert.Equal("T1", pulse.Instance);
                Assert.Equal("T#100ms", pulse.Preset);
                break;
            default:
                Assert.Fail($"Expected a timer element, got {elements[1].GetType().Name}.");
                break;
        }
    }

    [Fact]
    public void Round_trips_counters_with_reset_load_and_count_down()
    {
        var program = Program(
            Chain("N1", null, Contact("c1", "Ack"), new CounterUp { Id = "u1", Instance = "C1", Preset = "3", Reset = "Stop" }),
            Chain("N2", null, Contact("c2", "Ack"), new CounterDown { Id = "d1", Instance = "C2", Preset = "5", Load = "Ack" }),
            Chain("N3", null, new CounterUpDown { Id = "ud1", Instance = "C3", Preset = "10", CountDown = "Limit", Reset = "Stop", Load = "Ack" }));

        var networks = RoundTrip(program).Program.Networks;
        Assert.Equal(3, networks.Count);

        var up = Assert.IsType<CounterUp>(WithoutRails(networks[0])[1]);
        Assert.Equal("C1", up.Instance);
        Assert.Equal("3", up.Preset);
        Assert.Equal("Stop", up.Reset);

        var down = Assert.IsType<CounterDown>(WithoutRails(networks[1])[1]);
        Assert.Equal("C2", down.Instance);
        Assert.Equal("5", down.Preset);
        Assert.Equal("Ack", down.Load);

        var upDown = Assert.IsType<CounterUpDown>(WithoutRails(networks[2]).Single());
        Assert.Equal("C3", upDown.Instance);
        Assert.Equal("10", upDown.Preset);
        Assert.Equal("Limit", upDown.CountDown);
        Assert.Equal("Stop", upDown.Reset);
        Assert.Equal("Ack", upDown.Load);
    }

    // ---- 3. Compare (the writer's synthetic flag lowering, read in reverse) ---------------------------------------

    [Theory]
    [InlineData("GE")]
    [InlineData("GT")]
    [InlineData("EQ")]
    public void Round_trips_compare_into_one_compare_element(string @operator)
    {
        var program = Program(Chain("N4", null,
            Contact("c1", "Run"),
            new Compare { Id = "cmp", Operator = @operator, OperandA = "Count", OperandB = "Limit" },
            Coil("r", "CompareOut")));

        var read = RoundTrip(program);
        Assert.False(read.HasErrors);

        var elements = WithoutRails(Assert.Single(read.Program.Networks));
        Assert.Equal(3, elements.Count);

        var compare = Assert.IsType<Compare>(elements[1]);
        Assert.Equal(@operator, compare.Operator);
        Assert.Equal("Count", compare.OperandA);
        Assert.Equal("Limit", compare.OperandB);
        Assert.Null(compare.Variable);

        // The synthesised BOOL flag is folded back and removed from the interface list.
        var info = Assert.Single(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeCompareFolded);
        Assert.Equal(DiagnosticSeverity.Info, info.Severity);
        Assert.Contains("PLCmcp_Cmp_N4_cmp", info.Message);
        Assert.Equal("X2", info.ElementId);
        Assert.DoesNotContain(read.InterfaceVariables, v => v.Name.StartsWith("PLCmcp_Cmp_", StringComparison.Ordinal));
    }

    [Fact]
    public void Compare_keeps_the_power_flow_of_the_flag_contact()
    {
        var program = Program(Chain("N4", null,
            Contact("c1", "Run"),
            new Compare { Id = "cmp", Operator = "GE", OperandA = "Count", OperandB = "Limit" },
            Coil("r", "CompareOut")));

        var network = Assert.Single(RoundTrip(program).Program.Networks);
        Assert.Equal(3, network.Connections.Count); // rail → Run → Compare(flag contact) → coil
        Assert.Equal(new[] { LadderNetwork.LeftRailId, "X1", "X2" }, network.Connections.Select(c => c.FromElementId));
        Assert.Equal(new[] { "X1", "X2", "X3" }, network.Connections.Select(c => c.ToElementId));
    }

    // ---- 4. data blocks --------------------------------------------------------------------------------------------

    [Fact]
    public void Round_trips_move_and_arithmetic()
    {
        var program = Program(
            Chain("N1", null, Contact("c1", "Run"), new Move { Id = "mv", Source = "0", Target = "Count" }),
            Chain("N2", null, Contact("c2", "Run"), new Arithmetic { Id = "add", Operator = "ADD", OperandA = "Count", OperandB = "1", Target = "Count" }));

        var networks = RoundTrip(program).Program.Networks;

        var move = Assert.IsType<Move>(WithoutRails(networks[0])[1]);
        Assert.Equal("0", move.Source);
        Assert.Equal("Count", move.Target);

        var arithmetic = Assert.IsType<Arithmetic>(WithoutRails(networks[1])[1]);
        Assert.Equal("ADD", arithmetic.Operator);
        Assert.Equal("Count", arithmetic.OperandA);
        Assert.Equal("1", arithmetic.OperandB);
        Assert.Equal("Count", arithmetic.Target);
    }

    [Fact]
    public void Round_trips_function_block_call_arguments()
    {
        var program = Program(Chain("N1", null, Contact("c1", "Run"), new FunctionBlockCall
        {
            Id = "fb",
            BlockType = "RS",
            Instance = "RS1",
            Arguments = new Dictionary<string, string> { ["S"] = "Start", ["R1"] = "Stop" }
        }));

        var call = Assert.IsType<FunctionBlockCall>(WithoutRails(Assert.Single(RoundTrip(program).Program.Networks))[1]);
        Assert.Equal("RS", call.BlockType);
        Assert.Equal("RS1", call.Instance);
        Assert.Equal(2, call.Arguments.Count);
        Assert.Equal("Start", call.Arguments["S"]);
        Assert.Equal("Stop", call.Arguments["R1"]);
        Assert.DoesNotContain("EN", call.Arguments.Keys);
    }

    // ---- 5. comments -----------------------------------------------------------------------------------------------

    [Fact]
    public void Round_trips_network_header_and_rung_comments()
    {
        var titled = new LadderNetwork("N1", "Start / stop with seal-in", null,
            [PowerRailLeft.Create(), PowerRailRight.Create(), Contact("c1", "Start"), Coil("m", "Motor")],
            [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "m")], []);

        var noted = new LadderNetwork("N2", "Misc", "Extra detail",
            [
                PowerRailLeft.Create(), PowerRailRight.Create(), Contact("c2", "Ack"), Coil("l", "Lamp"),
                new RungComment { Id = "rc1", Text = "first note" }, new RungComment { Id = "rc2", Text = "second note" }
            ],
            [Edge(LadderNetwork.LeftRailId, "c2"), Edge("c2", "l")], []);

        var read = RoundTrip(Program(titled, noted));
        var networks = read.Program.Networks;
        Assert.Equal(2, networks.Count);

        Assert.Equal("Start / stop with seal-in", networks[0].Title);
        Assert.Null(networks[0].Comment);
        Assert.DoesNotContain(networks[0].Elements, e => e is RungComment);

        // Title and comment travel in ONE comment box joined with " — ", so the reader splits that separator again.
        Assert.Equal("Misc", networks[1].Title);
        Assert.Equal("Extra detail", networks[1].Comment);

        var notes = networks[1].Elements.OfType<RungComment>().ToList();
        Assert.Equal(["first note", "second note"], notes.Select(n => n.Text));
    }

    // ---- 6. interface ----------------------------------------------------------------------------------------------

    [Fact]
    public void Round_trips_interface_variables_of_every_kind()
    {
        var variables = new List<VariableDefinition>
        {
            V("Start", "BOOL", VariableKind.Input),
            V("Count", "INT", VariableKind.Internal),
            V("Speed", "INT", VariableKind.Constant, initial: "1500"),
            V("T1", "TON", VariableKind.Instance, comment: "fan timer"),
            V("Message", "STRING[80]", VariableKind.Internal),
            V("Motor", "BOOL", VariableKind.Output)
        };

        var read = RoundTrip(Program(Chain("N1", null, Contact("c1", "Start"), Coil("m", "Motor"))), variables);
        Assert.False(read.HasErrors);

        var byName = read.InterfaceVariables.ToDictionary(v => v.Name, StringComparer.Ordinal);
        Assert.Equal(6, byName.Count);

        Assert.Equal("BOOL", byName["Start"].DataType);
        Assert.Equal(VariableKind.Input, byName["Start"].Kind);

        Assert.Equal("BOOL", byName["Motor"].DataType);
        Assert.Equal(VariableKind.Output, byName["Motor"].Kind);

        Assert.Equal("INT", byName["Count"].DataType);
        Assert.Equal(VariableKind.Internal, byName["Count"].Kind);

        Assert.Equal("1500", byName["Speed"].InitialValue);
        Assert.Equal(VariableKind.Constant, byName["Speed"].Kind);

        // <derived name="TON"/> and an FB instance type come back as an Instance variable.
        Assert.Equal("TON", byName["T1"].DataType);
        Assert.Equal(VariableKind.Instance, byName["T1"].Kind);
        Assert.Equal("fan timer", byName["T1"].Comment);

        // <string length="80"/> inverts to STRING[80].
        Assert.Equal("STRING[80]", byName["Message"].DataType);
    }

    [Fact]
    public void Reads_the_program_id_from_the_content_header_and_can_override_it()
    {
        var program = Program(Chain("N1", null, Contact("c1", "Start"), Coil("m", "Motor")));

        Assert.Equal("PlcDemo", RoundTrip(program).Program.ProgramId);

        var overridden = RoundTrip(program, readOptions: new PlcopenReadOptions { ProgramId = "Imported" });
        Assert.Equal("Imported", overridden.Program.ProgramId);

        Assert.Equal("Main", RoundTrip(program).PouName);
        Assert.Equal(LadderIrSchema.Version, RoundTrip(program).Program.SchemaVersion);
    }

    // ---- 7. whole-document inversion ------------------------------------------------------------------------------

    [Fact]
    public void Inverts_a_writer_document_back_into_the_same_element_graph()
    {
        var program = Program(
            Chain("N1", "Start / stop with seal-in", Contact("c1", "Start"), NcContact("c2", "Stop"), Contact("c3", "T1.Q"), Coil("m", "Motor")),
            Chain("N2", "Fan after 3 s", Contact("c4", "Start"), new TimerOn { Id = "t1", Instance = "T1", Preset = "T#3s" }),
            Chain("N3", "Box count", Contact("c5", "Ack"), new CounterUp { Id = "cnt", Instance = "C1", Preset = "3", Reset = "Stop" }),
            Chain("N4", "Compare", Contact("c6", "Run"), new Compare { Id = "cmp", Operator = "GE", OperandA = "Count", OperandB = "Limit" }, Coil("r", "CompareOut")),
            Chain("N5", "Data", Contact("c7", "Run"), new Move { Id = "mv", Source = "0", Target = "Count" }),
            Chain("N6", "Math", Contact("c8", "Run"), new Arithmetic { Id = "add", Operator = "ADD", OperandA = "Count", OperandB = "1", Target = "Count" }),
            Chain("N7", "Call", Contact("c9", "Run"), new FunctionBlockCall
            {
                Id = "fb", BlockType = "RS", Instance = "RS1",
                Arguments = new Dictionary<string, string> { ["S"] = "Start", ["R1"] = "Stop" }
            }));

        var read = RoundTrip(program, [V("Start", "BOOL", VariableKind.Input), V("T1", "TON", VariableKind.Instance)]);
        Assert.False(read.HasErrors);

        // Same networks, same element kinds and fields, same wiring (element ids are re-derived from localIds).
        Assert.Equal(Describe(program), Describe(read.Program));
        Assert.Equal(7, read.Program.Networks.Count);
        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeSharedRails && d.Severity == DiagnosticSeverity.Info);
    }

    [Fact]
    public void Reading_the_written_form_of_a_read_program_is_stable()
    {
        var program = Program(
            Chain("N1", null, Contact("c1", "Start"), NcContact("c2", "Stop"), Coil("m", "Motor")),
            Chain("N2", null, Contact("c3", "Start"), new TimerOn { Id = "t1", Instance = "T1", Preset = "T#3s" }));

        var first = RoundTrip(program).Program;
        var second = RoundTrip(first).Program;

        Assert.Equal(Describe(first), Describe(second));
    }

    // ---- 8. malformed / unsupported input -------------------------------------------------------------------------

    [Fact]
    public void Reports_BD_PLCOPEN_101_for_malformed_xml()
    {
        var read = new PlcopenLdReader().Read("<project><types><pous>");

        Assert.True(read.HasErrors);
        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeMalformedDocument);
        Assert.Empty(read.Program.Networks);
        Assert.Equal(PlcopenLdReader.DefaultProgramId, read.Program.ProgramId);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_101_for_a_document_that_is_not_a_plcopen_project()
    {
        var read = new PlcopenLdReader().Read("<html xmlns=\"http://www.w3.org/1999/xhtml\"><body /></html>");

        Assert.True(read.HasErrors);
        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeMalformedDocument);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_101_when_the_pou_section_is_missing()
    {
        var read = new PlcopenLdReader().Read($"""<project xmlns="{Ns}"><contentHeader name="X" /></project>""");

        Assert.True(read.HasErrors);
        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeMalformedDocument);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_102_when_no_pou_has_an_ld_body()
    {
        var read = new PlcopenLdReader().Read(Crafted(Ns, [StPou("Main")]));

        Assert.True(read.HasErrors);
        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodePouWithoutLdBody);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_119_when_the_requested_pou_does_not_exist()
    {
        var read = new PlcopenLdReader().Read(
            Crafted(Ns, [Pou("Main", LeftRail(0), ContactXml(1, "Start", 0))]),
            new PlcopenReadOptions { PouName = "Other" });

        Assert.True(read.HasErrors);
        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodePouNotFound);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_114_when_several_pous_have_ld_bodies()
    {
        var read = new PlcopenLdReader().Read(Crafted(Ns,
        [
            Pou("Main", LeftRail(0), ContactXml(1, "Start", 0)),
            Pou("Aux", LeftRail(0), ContactXml(1, "Ack", 0))
        ]));

        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeMultipleLdPous);
        Assert.Equal("Main", read.PouName);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_103_for_an_unknown_body_element()
    {
        var read = new PlcopenLdReader().Read(CraftedLd(Ns,
        [
            LeftRail(0), ContactXml(1, "Start", 0), new XElement(Ns + "continuation", new XAttribute("localId", 9))
        ]));

        var warning = Assert.Single(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeUnknownElement);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("continuation", warning.Message);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_104_for_an_unknown_connection_target()
    {
        var read = new PlcopenLdReader().Read(CraftedLd(Ns, [LeftRail(0), ContactXml(1, "Start", 0, 77)]));

        var warning = Assert.Single(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeUnknownReference);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("77", warning.Message);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_105_for_an_element_without_incoming_power_flow()
    {
        var read = new PlcopenLdReader().Read(CraftedLd(Ns, [LeftRail(0), CoilXml(1, "Motor")]));

        var warning = Assert.Single(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeUnfedElement);
        Assert.Equal("NET_1", warning.NetworkId);
        Assert.Equal("X1", warning.ElementId);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_106_for_power_flow_feedback()
    {
        var read = new PlcopenLdReader().Read(CraftedLd(Ns,
        [
            LeftRail(0), ContactXml(1, "A", 2), ContactXml(2, "B", 1)
        ]));

        var warning = Assert.Single(read.Diagnostics, d => d.Code == PlcopenLdReader.CodePowerFlowCycle);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal(2, Assert.Single(read.Program.Networks).Connections.Count); // edges are kept
    }

    [Fact]
    public void Reports_BD_PLCOPEN_107_for_a_comment_box_without_any_network()
    {
        var read = new PlcopenLdReader().Read(CraftedLd(Ns, [LeftRail(0), CommentXml(4, 20, "orphan note")]));

        Assert.Empty(read.Program.Networks);
        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeOrphanComment);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_108_for_a_comparison_block_without_a_flag_contact()
    {
        var read = new PlcopenLdReader().Read(CraftedLd(Ns,
        [
            LeftRail(0),
            CompareBlockXml(1, "GE", ("IN1", 5L), ("IN2", 6L)),
            InVariableXml(5, "Count"),
            InVariableXml(6, "Limit"),
            OutVariableXml(7, 1, "OUT", "Unread_Flag")
        ]));

        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeCompareFlagMissing);
        Assert.DoesNotContain(read.Program.Networks, n => n.Elements.Any(e => e is Compare));
    }

    [Fact]
    public void Reports_BD_PLCOPEN_109_for_a_timer_without_a_preset()
    {
        var read = new PlcopenLdReader().Read(CraftedLd(Ns,
        [
            LeftRail(0), TimerBlockXml(1, "TON", "T1", ("IN", 0L))
        ]));

        Assert.True(read.HasErrors);
        var error = Assert.Single(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeBlockIncomplete);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains("PT", error.Message);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_110_for_a_duplicate_local_id()
    {
        var read = new PlcopenLdReader().Read(CraftedLd(Ns,
        [
            LeftRail(0), ContactXml(1, "Start", 0), ContactXml(1, "Stop", 0)
        ]));

        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeDuplicateLocalId);
        Assert.Single(read.Program.Networks);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_111_for_a_contact_without_a_variable()
    {
        var read = new PlcopenLdReader().Read(CraftedLd(Ns, [LeftRail(0), ContactXml(1, null, 0)]));

        var error = Assert.Single(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeVariableMissing);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Empty(read.Program.Networks);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_115_for_a_body_element_without_a_local_id()
    {
        var read = new PlcopenLdReader().Read(CraftedLd(Ns,
        [
            LeftRail(0), new XElement(Ns + "contact", new XElement(Ns + "variable", "Start"))
        ]));

        var error = Assert.Single(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeMissingLocalId);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_116_for_an_unrepresentable_block()
    {
        var read = new PlcopenLdReader().Read(CraftedLd(Ns,
        [
            LeftRail(0), CustomBlockXml(1, "KEEP", null, ("EN", 0L), ("IN", 5L)), InVariableXml(5, "Motor")
        ]));

        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeBlockNotRepresentable);
        Assert.Empty(read.Program.Networks);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_118_for_a_foreign_namespace_but_still_reads_by_local_name()
    {
        var foreign = XNamespace.Get("http://www.plcopen.org/xml/tc6_0200");
        var read = new PlcopenLdReader().Read(
            CraftedLd(Ns, [LeftRail(0), ContactXml(1, "Start", 0)])
                .Replace(PlcopenLdWriter.TargetNamespace, "http://www.plcopen.org/xml/tc6_0200", StringComparison.Ordinal));

        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeUnexpectedNamespace);
        Assert.Equal("Start", Assert.IsType<NormallyOpenContact>(WithoutRails(Assert.Single(read.Program.Networks)).Single()).Variable);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_120_for_a_connection_that_is_not_power_flow()
    {
        // The right power rail never sources power; the edge has to be dropped, not silently wired.
        var read = new PlcopenLdReader().Read(CraftedLd(Ns,
        [
            LeftRail(0), RightRail(2147483647), CoilXml(1, "Motor", 2147483647)
        ]));

        var warning = Assert.Single(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeEdgeNotRepresentable);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal("X1", warning.ElementId);
        Assert.Empty(Assert.Single(read.Program.Networks).Connections);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_121_for_inout_variables()
    {
        var interfaceElement = new XElement(Ns + "interface",
            new XElement(Ns + "inOutVars",
                new XElement(Ns + "variable", new XAttribute("name", "Shared"),
                    new XElement(Ns + "type", new XElement(Ns + "BOOL")))));

        var read = new PlcopenLdReader().Read(Crafted(Ns, [PouWithInterface("Main", interfaceElement, LeftRail(0), ContactXml(1, "Shared", 0))]));

        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeInOutVariables);
        Assert.Equal(VariableKind.Input, read.InterfaceVariables.Single(v => v.Name == "Shared").Kind);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_122_for_an_unnamed_interface_variable()
    {
        var interfaceElement = new XElement(Ns + "interface",
            new XElement(Ns + "inputVars",
                new XElement(Ns + "variable", new XElement(Ns + "type", new XElement(Ns + "BOOL")))));

        var read = new PlcopenLdReader().Read(Crafted(Ns, [PouWithInterface("Main", interfaceElement, LeftRail(0), ContactXml(1, "Start", 0))]));

        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeUnnamedVariable);
        Assert.Empty(read.InterfaceVariables);
    }

    [Fact]
    public void Reports_BD_PLCOPEN_117_for_an_unreferenced_in_variable()
    {
        var read = new PlcopenLdReader().Read(CraftedLd(Ns, [LeftRail(0), ContactXml(1, "Start", 0), InVariableXml(9, "NobodyReadsMe")]));

        Assert.Contains(read.Diagnostics, d => d.Code == PlcopenLdReader.CodeUnusedAuxiliary);
    }

    [Fact]
    public void Reads_a_file_written_by_the_writer()
    {
        var directory = Path.Combine(Path.GetTempPath(), "plcopen-reader-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var program = Program(Chain("N1", "Start / stop", Contact("c1", "Start"), Coil("m", "Motor")));
            new PlcopenLdWriter().WriteFile(program, [V("Start", "BOOL", VariableKind.Input)], directory, "PLC.xml", Stable());

            var read = new PlcopenLdReader().ReadFile(Path.Combine(directory, "PLC.xml"));

            Assert.False(read.HasErrors);
            Assert.Equal("Start / stop", Assert.Single(read.Program.Networks).Title);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // ---- crafted document builders ---------------------------------------------------------------------------------

    private static string Crafted(XNamespace ns, IEnumerable<XElement> pous)
    {
        var document = new XDocument(new XElement(ns + "project",
            new XAttribute(XNamespace.Xmlns + "xhtml", PlcopenLdWriter.XhtmlNamespace),
            new XElement(ns + "fileHeader",
                new XAttribute("companyName", "CODESYS"),
                new XAttribute("productName", "CODESYS"),
                new XAttribute("productVersion", "3.5"),
                new XAttribute("creationDateTime", "2025-01-01T00:00:00")),
            new XElement(ns + "contentHeader", new XAttribute("name", "Crafted")),
            new XElement(ns + "types",
                new XElement(ns + "dataTypes"),
                new XElement(ns + "pous", pous))));

        return document.ToString();
    }

    /// <summary>A single <c>Main</c> POU with an empty interface and the given LD body children.</summary>
    private static string CraftedLd(XNamespace ns, params XElement[] ldChildren) => Crafted(ns, [Pou(ns, "Main", null, ldChildren)]);

    private static XElement Pou(XNamespace ns, string name, XElement? interfaceElement, params XElement[] ldChildren) =>
        new(ns + "pou",
            new XAttribute("name", name),
            new XAttribute("pouType", "program"),
            interfaceElement ?? new XElement(ns + "interface"),
            new XElement(ns + "body", new XElement(ns + "LD", ldChildren)));

    private static XElement Pou(string name, params XElement[] ldChildren) => Pou(Ns, name, null, ldChildren);

    private static XElement PouWithInterface(string name, XElement interfaceElement, params XElement[] ldChildren) =>
        Pou(Ns, name, interfaceElement, ldChildren);

    private static XElement StPou(string name) =>
        new(Ns + "pou",
            new XAttribute("name", name),
            new XAttribute("pouType", "program"),
            new XElement(Ns + "body", new XElement(Ns + "ST", new XElement(Xh + "p", "x := 1;"))));

    private static XElement Position(int y = 40) => new(Ns + "position", new XAttribute("x", 40), new XAttribute("y", y));

    private static XElement Ref(long localId, string? formalParameter = null)
    {
        var connection = new XElement(Ns + "connection", new XAttribute("refLocalId", localId));
        if (formalParameter is not null) connection.Add(new XAttribute("formalParameter", formalParameter));
        return connection;
    }

    private static XElement InPoints(params long[] sources) => new(Ns + "connectionPointIn", sources.Select(s => Ref(s)));

    private static XElement LeftRail(long localId) =>
        new(Ns + "leftPowerRail", new XAttribute("localId", localId), Position(), new XElement(Ns + "connectionPointOut"));

    private static XElement RightRail(long localId) =>
        new(Ns + "rightPowerRail", new XAttribute("localId", localId), Position(), new XElement(Ns + "connectionPointIn"));

    private static XElement ContactXml(long localId, string? variable, params long[] sources) =>
        new(Ns + "contact",
            new XAttribute("localId", localId),
            Position(),
            InPoints(sources),
            new XElement(Ns + "connectionPointOut"),
            new XElement(Ns + "variable", variable));

    private static XElement CoilXml(long localId, string? variable, params long[] sources) =>
        new(Ns + "coil",
            new XAttribute("localId", localId),
            Position(),
            InPoints(sources),
            new XElement(Ns + "connectionPointOut"),
            new XElement(Ns + "variable", variable));

    private static XElement CommentXml(long localId, int y, string text) =>
        new(Ns + "comment",
            new XAttribute("localId", localId),
            new XAttribute("height", 0),
            new XAttribute("width", 0),
            Position(y),
            new XElement(Ns + "content", new XElement(Xh + "p", text)));

    private static XElement InVariableXml(long localId, string expression) =>
        new(Ns + "inVariable",
            new XAttribute("localId", localId),
            Position(),
            new XElement(Ns + "connectionPointOut"),
            new XElement(Ns + "expression", expression));

    private static XElement OutVariableXml(long localId, long blockId, string formalParameter, string expression) =>
        new(Ns + "outVariable",
            new XAttribute("localId", localId),
            Position(),
            new XElement(Ns + "connectionPointIn", Ref(blockId, formalParameter)),
            new XElement(Ns + "expression", expression));

    private static XElement CustomBlockXml(long localId, string typeName, string? instance, params (string Formal, long Source)[] pins) =>
        new(Ns + "block",
            new XAttribute("localId", localId),
            new XAttribute("typeName", typeName),
            instance is null ? null : new XAttribute("instanceName", instance),
            Position(),
            new XElement(Ns + "inputVariables", pins.Select(pin =>
                new XElement(Ns + "variable",
                    new XAttribute("formalParameter", pin.Formal),
                    InPoints(pin.Source)))),
            new XElement(Ns + "inOutVariables"),
            new XElement(Ns + "outputVariables"));

    private static XElement TimerBlockXml(long localId, string typeName, string instance, params (string Formal, long Source)[] pins) =>
        CustomBlockXml(localId, typeName, instance, pins);

    /// <summary>A comparison block exactly as the writer emits it: no instanceName, no EN, IN1/IN2 fed by inVariables.</summary>
    private static XElement CompareBlockXml(long localId, string typeName, params (string Formal, long Source)[] pins) =>
        new(Ns + "block",
            new XAttribute("localId", localId),
            new XAttribute("typeName", typeName),
            new XAttribute("height", 60),
            new XAttribute("width", 80),
            Position(),
            new XElement(Ns + "inputVariables", pins.Select(pin =>
                new XElement(Ns + "variable",
                    new XAttribute("formalParameter", pin.Formal),
                    InPoints(pin.Source)))),
            new XElement(Ns + "inOutVariables"),
            new XElement(Ns + "outputVariables",
                new XElement(Ns + "variable", new XAttribute("formalParameter", "OUT"), new XElement(Ns + "connectionPointOut"))));
}
