using System.Xml.Linq;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Plcopen;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Tests.Plcopen;

/// <summary>
/// Contract tests of the PLCopen TC6_0201 LD writer. Assertions are locked to the real-export evidence stored in the
/// research folder: a TwinCAT-layout LD body (hub-generated) and a Beremiz tc6_0201 export. Locked rules: flat LD body
/// with POU-unique localIds (0 = shared left rail, 2147483647 = shared right rail), unilateral connections (only
/// <c>connectionPointIn</c> carries <c>connection</c> refs; every <c>connectionPointOut</c> is empty), default
/// attributes omitted, expression pins fed by standalone <c>inVariable</c> elements, Compare lowered to a synthetic
/// BOOL flag + comparison block + contact, VendorInstruction rejected with an Error.
/// </summary>
public class PlcopenLdWriterTests
{
    private static readonly XNamespace Ns = PlcopenLdWriter.TargetNamespace;
    private static readonly XNamespace Xh = PlcopenLdWriter.XhtmlNamespace;

    private static PlcopenWriteOptions Stable() => new()
    {
        CreationDateTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    private static PlcopenWriteResult Write(LadderProgram program, IReadOnlyList<VariableDefinition>? variables = null, PlcopenWriteOptions? options = null)
        => new PlcopenLdWriter().Write(program, variables, options);

    // ---- sample program ------------------------------------------------------------------------------------------

    private static LadderProgram Program(params LadderNetwork[] networks) =>
        new("PlcDemo", "PLCmcp sample", networks);

    private static LadderNetwork Net(string id, string? title, LadderElement[] elements, LadderConnection[] connections) =>
        new(id, title, null, elements, connections, []);

    private static LadderElement Contact(string id, string variable) => new NormallyOpenContact { Id = id, Variable = variable };
    private static LadderElement NcContact(string id, string variable) => new NormallyClosedContact { Id = id, Variable = variable };
    private static LadderElement PContact(string id, string variable) => new PositiveEdgeContact { Id = id, Variable = variable };
    private static LadderElement NContact(string id, string variable) => new NegativeEdgeContact { Id = id, Variable = variable };
    private static LadderElement Coil(string id, string variable) => new OutputCoil { Id = id, Variable = variable };
    private static LadderConnection Edge(string from, string to) => new(from, LadderElement.OutPort, to, LadderElement.InPort);

    private static VariableDefinition V(string name, string dataType, VariableKind kind, string? initial = null) =>
        new() { Name = name, DataType = dataType, Kind = kind, InitialValue = initial };

    private static List<VariableDefinition> Variables() =>
    [
        V("Start", "BOOL", VariableKind.Input),
        V("Stop", "BOOL", VariableKind.Input),
        V("Ack", "BOOL", VariableKind.Input),
        V("Limit", "BOOL", VariableKind.Input),
        V("Motor", "BOOL", VariableKind.Output),
        V("Fan", "BOOL", VariableKind.Output),
        V("Full", "BOOL", VariableKind.Output),
        V("Lamp", "BOOL", VariableKind.Output),
        V("Count", "INT", VariableKind.Internal),
        V("Speed", "INT", VariableKind.Constant, "1500"),
        V("T1", "TON", VariableKind.Instance),
        V("T2", "TON", VariableKind.Instance),
        V("T3", "TP", VariableKind.Instance),
        V("C1", "CTU", VariableKind.Instance),
        V("C2", "CTD", VariableKind.Instance),
        V("C3", "CTUD", VariableKind.Instance),
        V("RS1", "RS", VariableKind.Instance)
    ];

    /// <summary>Five networks covering ALL 22 IR element kinds (exactly one VendorInstruction → the only Error).</summary>
    private static LadderProgram Sample()
    {
        var n1 = Net("N1", "Start / stop with seal-in",
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            Contact("c1", "Start"), NcContact("c2", "Stop"), Contact("c3", "T1.Q"), Coil("m", "Motor")
        ],
        [
            Edge(LadderNetwork.LeftRailId, "c1"), Edge(LadderNetwork.LeftRailId, "c3"), Edge(LadderNetwork.LeftRailId, "c2"),
            Edge("c1", "m"), Edge("c3", "m")
        ]);

        var n2 = Net("N2", "Fan after 3 s",
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            Contact("c4", "Start"),
            new TimerOn { Id = "t1", Instance = "T1", Preset = "T#3s" },
            Coil("fan", "Fan")
        ],
        [Edge(LadderNetwork.LeftRailId, "c4"), Edge("c4", "t1"), Edge("t1", "fan")]);

        var n3 = Net("N3", "Box count",
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            Contact("c5", "Ack"),
            new CounterUp { Id = "cnt", Instance = "C1", Preset = "3", Reset = "Stop" },
            new SetCoil { Id = "full", Variable = "Full" }
        ],
        [Edge(LadderNetwork.LeftRailId, "c5"), Edge("c5", "cnt"), Edge("cnt", "full")]);

        var n4 = Net("N4", "Data operations",
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            new Compare { Id = "cmp", Operator = "GE", OperandA = "Count", OperandB = "Limit" },
            new Move { Id = "mv", Source = "0", Target = "Count" },
            new Arithmetic { Id = "add", Operator = "ADD", OperandA = "Count", OperandB = "1", Target = "Count" },
            new FunctionBlockCall
            {
                Id = "fb", BlockType = "RS", Instance = "RS1",
                Arguments = new Dictionary<string, string> { ["S"] = "Start", ["R1"] = "Stop" }
            }
        ],
        [
            Edge(LadderNetwork.LeftRailId, "cmp"), Edge(LadderNetwork.LeftRailId, "mv"),
            Edge(LadderNetwork.LeftRailId, "add"), Edge(LadderNetwork.LeftRailId, "fb")
        ]);

        var n5 = Net("N5", "Instruction coverage",
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            PContact("p1", "Start"), NContact("n1", "Stop"),
            new TimerOff { Id = "tof", Instance = "T2", Preset = "T#5s" },
            new TimerPulse { Id = "tp", Instance = "T3", Preset = "T#100ms" },
            new CounterDown { Id = "ctd", Instance = "C2", Preset = "5", Load = "Ack" },
            new CounterUpDown { Id = "ctud", Instance = "C3", Preset = "10", CountDown = "Limit", Reset = "Stop", Load = "Ack" },
            new NegatedCoil { Id = "lamp", Variable = "Lamp" },
            new ResetCoil { Id = "rmot", Variable = "Motor" },
            new RungComment { Id = "rc", Text = "N5 misc instructions" },
            new VendorInstruction { Id = "vend", Vendor = "Omron", InstructionCode = "KEEP", Operands = ["Motor"] }
        ],
        [
            Edge(LadderNetwork.LeftRailId, "p1"), Edge(LadderNetwork.LeftRailId, "n1"), Edge(LadderNetwork.LeftRailId, "tof"),
            Edge(LadderNetwork.LeftRailId, "tp"), Edge(LadderNetwork.LeftRailId, "ctd"), Edge(LadderNetwork.LeftRailId, "ctud"),
            Edge(LadderNetwork.LeftRailId, "lamp"), Edge(LadderNetwork.LeftRailId, "rmot")
        ]);

        return Program(n1, n2, n3, n4, n5);
    }

    // ---- XML query helpers ---------------------------------------------------------------------------------------

    private static XElement ContactOf(XDocument doc, string variable) =>
        doc.Descendants(Ns + "contact").Single(c => (string?)c.Element(Ns + "variable") == variable);

    private static XElement CoilOf(XDocument doc, string variable, string? storage = null, bool? negated = null) =>
        doc.Descendants(Ns + "coil").Single(c => (string?)c.Element(Ns + "variable") == variable
                                                 && (string?)c.Attribute("storage") == storage
                                                 && (negated == null || ((string?)c.Attribute("negated") == "true") == negated));

    private static long[] InRefs(XElement element) =>
        element.Element(Ns + "connectionPointIn")!
            .Elements(Ns + "connection")
            .Select(c => (long)c.Attribute("refLocalId")!)
            .ToArray();

    private static XElement ElementWithId(XDocument doc, long localId) =>
        doc.Descendants().Single(e => (long?)e.Attribute("localId") == localId);

    // ---- 1. project layout ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData(PlcopenProfile.Codesys, "CODESYS", "CODESYS", "3.5")]
    [InlineData(PlcopenProfile.Sysmac, "Omron", "Sysmac Studio", "1.x")]
    public void Writes_tc6_0201_project_layout(PlcopenProfile profile, string company, string product, string version)
    {
        var doc = Write(Sample(), Variables(), new PlcopenWriteOptions { Profile = profile, CreationDateTime = Stable().CreationDateTime }).LoadXml();

        var root = doc.Root!;
        Assert.Equal("project", root.Name.LocalName);
        Assert.Equal(Ns, root.Name.Namespace);
        Assert.Equal(PlcopenLdWriter.XhtmlNamespace, root.Attribute(XNamespace.Xmlns + "xhtml")?.Value);

        var fileHeader = root.Element(Ns + "fileHeader")!;
        Assert.Equal(company, fileHeader.Attribute("companyName")?.Value);
        Assert.Equal(product, fileHeader.Attribute("productName")?.Value);
        Assert.Equal(version, fileHeader.Attribute("productVersion")?.Value);
        Assert.Equal("2025-01-01T00:00:00", fileHeader.Attribute("creationDateTime")?.Value);

        var contentHeader = root.Element(Ns + "contentHeader")!;
        Assert.Equal("PlcDemo", contentHeader.Attribute("name")?.Value); // ProjectName ?? ProgramId
        var coordinateInfo = contentHeader.Element(Ns + "coordinateInfo")!;
        Assert.Equal(["fbd", "ld", "sfc"], coordinateInfo.Elements().Select(e => e.Name.LocalName).ToArray());
        foreach (var language in coordinateInfo.Elements())
        {
            var scaling = language.Element(Ns + "scaling")!;
            Assert.Equal("1", scaling.Attribute("x")?.Value);
            Assert.Equal("1", scaling.Attribute("y")?.Value);
        }

        var types = root.Element(Ns + "types")!;
        Assert.Empty(types.Element(Ns + "dataTypes")!.Elements());
        var pou = types.Element(Ns + "pous")!.Element(Ns + "pou")!;
        Assert.Equal("Main", pou.Attribute("name")?.Value);
        Assert.Equal("program", pou.Attribute("pouType")?.Value);
        Assert.NotNull(pou.Element(Ns + "interface"));
        Assert.NotNull(pou.Element(Ns + "body")!.Element(Ns + "LD"));

        var task = root.Element(Ns + "instances")!.Element(Ns + "configurations")!.Element(Ns + "configuration")!
            .Element(Ns + "resource")!.Element(Ns + "task")!;
        Assert.Equal("Config0", task.Parent!.Parent!.Attribute("name")?.Value); // resource → configuration
        Assert.Equal("Res0", task.Parent!.Attribute("name")?.Value);
        Assert.Equal("MainTask", task.Attribute("name")?.Value);
        Assert.Equal("T#20ms", task.Attribute("interval")?.Value); // IEC time literal, NOT xs:duration PT0.02S
        Assert.Equal("0", task.Attribute("priority")?.Value);
        var pouInstance = task.Element(Ns + "pouInstance")!;
        Assert.Equal("Main_Instance", pouInstance.Attribute("name")?.Value);
        Assert.Equal("Main", pouInstance.Attribute("typeName")?.Value);
    }

    // ---- 2. contact/coil form ------------------------------------------------------------------------------------

    [Fact]
    public void Writes_contacts_and_coils_in_evidence_child_order()
    {
        var doc = Write(Sample(), Variables(), Stable()).LoadXml();

        // Child order locked by the real exports: position, connectionPointIn, connectionPointOut, variable.
        var order = new[] { "position", "connectionPointIn", "connectionPointOut", "variable" };
        var everything = doc.Descendants(Ns + "contact").Concat(doc.Descendants(Ns + "coil")).ToList();
        Assert.All(everything, e => Assert.Equal(order, e.Elements().Select(x => x.Name.LocalName).ToArray()));

        // Default attributes are omitted; only non-defaults appear.
        var ncStop = doc.Descendants(Ns + "contact").Single(c => c.Attribute("negated")?.Value == "true");
        Assert.Equal("Stop", ncStop.Element(Ns + "variable")?.Value);
        Assert.Null(ncStop.Attribute("edge"));
        Assert.Null(ncStop.Attribute("storage"));

        var pContact = doc.Descendants(Ns + "contact").Single(c => c.Attribute("edge")?.Value == "rising");
        Assert.Equal("Start", pContact.Element(Ns + "variable")?.Value);
        Assert.Null(pContact.Attribute("negated"));
        var nContact = doc.Descendants(Ns + "contact").Single(c => c.Attribute("edge")?.Value == "falling");
        Assert.Equal("Stop", nContact.Element(Ns + "variable")?.Value);

        Assert.Equal("Full", doc.Descendants(Ns + "coil").Single(c => c.Attribute("storage")?.Value == "set").Element(Ns + "variable")?.Value);
        Assert.Equal("Motor", doc.Descendants(Ns + "coil").Single(c => c.Attribute("storage")?.Value == "reset").Element(Ns + "variable")?.Value);
        var negatedCoil = doc.Descendants(Ns + "coil").Single(c => c.Attribute("negated")?.Value == "true");
        Assert.Equal("Lamp", negatedCoil.Element(Ns + "variable")?.Value);
        Assert.Null(negatedCoil.Attribute("storage"));

        // Plain forms carry none of the three attributes.
        var plainMotor = CoilOf(doc, "Motor", negated: false); // storage=null matches coils without the attribute
        Assert.Null(plainMotor.Attribute("edge"));
        Assert.Equal("Motor", plainMotor.Element(Ns + "variable")?.Value);
    }

    // ---- 3. wiring ------------------------------------------------------------------------------------------------

    [Fact]
    public void Wires_unilateral_connections_and_joins()
    {
        var net = Net("N1", null,
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            Contact("c1", "Start"), NcContact("c2", "Stop"), Contact("c3", "T1.Q"), Coil("m", "Motor")
        ],
        [
            Edge(LadderNetwork.LeftRailId, "c1"), Edge(LadderNetwork.LeftRailId, "c3"), Edge(LadderNetwork.LeftRailId, "c2"),
            Edge("c1", "m"), Edge("c3", "m")
        ]);
        var doc = Write(Program(net), Variables(), Stable()).LoadXml();

        var c1 = ContactOf(doc, "Start");
        var c2 = ContactOf(doc, "Stop");
        var c3 = ContactOf(doc, "T1.Q");
        var motor = CoilOf(doc, "Motor");

        // Join: several connection children under one connectionPointIn = implicit OR, in connection order.
        Assert.Equal(new[] { (long)c1.Attribute("localId")!, (long)c3.Attribute("localId")! }, InRefs(motor));
        // Contact straight off the shared left rail (localId 0).
        Assert.Equal(new[] { PlcopenLdWriter.LeftRailLocalId }, InRefs(c2));

        // Unilateral: connectionPointOut is always empty on contacts and coils.
        Assert.All(doc.Descendants(Ns + "contact").Concat(doc.Descendants(Ns + "coil")),
            e => Assert.Empty(e.Element(Ns + "connectionPointOut")!.Elements()));

        // The shared rails never take part as connection targets.
        var left = doc.Descendants(Ns + "leftPowerRail").Single();
        Assert.Equal(PlcopenLdWriter.LeftRailLocalId, (long)left.Attribute("localId")!);
        Assert.Empty(left.Element(Ns + "connectionPointOut")!.Elements());
        Assert.Empty(doc.Descendants(Ns + "connection")
            .Where(c => (long)c.Attribute("refLocalId")! == PlcopenLdWriter.RightRailLocalId));
    }

    // ---- 4. TON block ----------------------------------------------------------------------------------------------

    [Fact]
    public void Writes_ton_block_with_power_input_and_preset_variable()
    {
        var doc = Write(Sample(), Variables(), Stable()).LoadXml();

        var ton = doc.Descendants(Ns + "block").Single(b => b.Attribute("typeName")?.Value == "TON");
        Assert.Equal("T1", ton.Attribute("instanceName")?.Value);
        Assert.Equal("100", ton.Attribute("width")?.Value); // timers are wide blocks
        Assert.Equal("100", ton.Attribute("height")?.Value); // (2 inputs + 2 outputs + 1) * 20

        // In ← the feeding contact's localId; PT ← a standalone inVariable expression (TwinCAT export form).
        var inputs = ton.Element(Ns + "inputVariables")!.Elements(Ns + "variable").ToList();
        var inPin = inputs.Single(v => v.Attribute("formalParameter")?.Value == "IN");
        var ptPin = inputs.Single(v => v.Attribute("formalParameter")?.Value == "PT");
        var inContact = ElementWithId(doc, InRefs(inPin).Single());
        Assert.Equal("contact", inContact.Name.LocalName);
        Assert.Equal("Start", inContact.Element(Ns + "variable")?.Value);
        var preset = ElementWithId(doc, InRefs(ptPin).Single());
        Assert.Equal("inVariable", preset.Name.LocalName);
        Assert.Equal("T#3s", preset.Element(Ns + "expression")?.Value);

        // Timer outputs are plain pins (no EN/ENO on timers).
        var outputs = ton.Element(Ns + "outputVariables")!.Elements(Ns + "variable").ToList();
        Assert.Equal(["Q", "ET"], outputs.Select(v => v.Attribute("formalParameter")?.Value).ToArray());
        Assert.All(outputs, v => Assert.Empty(v.Element(Ns + "connectionPointOut")!.Elements()));
    }

    // ---- 5. block pin sets -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("TON", "T1", "IN|PT", "Q|ET")]
    [InlineData("TOF", "T2", "IN|PT", "Q|ET")]
    [InlineData("TP", "T3", "IN|PT", "Q|ET")]
    [InlineData("CTU", "C1", "CU|PV|RESET", "Q|CV")] // CounterUp.Reset arrives as an extra RESET input pin
    [InlineData("CTD", "C2", "CD|PV|LOAD", "Q|CV")] // CounterDown.Load arrives as an extra LOAD input pin
    [InlineData("CTUD", "C3", "CU|PV|CD|RESET|LOAD", "QU|QD|CV")]
    [InlineData("MOVE", "", "EN|IN", "ENO|OUT")]
    [InlineData("ADD", "", "EN|IN1|IN2", "ENO|OUT")]
    [InlineData("RS", "RS1", "EN|R1|S", "ENO")]
    [InlineData("GE", "", "IN1|IN2", "OUT")]
    public void Writes_expected_pin_sets_for_every_block_kind(string typeName, string instance, string inputs, string outputs)
    {
        var doc = Write(Sample(), Variables(), Stable()).LoadXml();
        var block = doc.Descendants(Ns + "block").Single(b => b.Attribute("typeName")?.Value == typeName);

        if (instance.Length == 0)
            Assert.Null(block.Attribute("instanceName")); // Compare/Move/Arithmetic carry no instance
        else
            Assert.Equal(instance, block.Attribute("instanceName")?.Value);

        var actualInputs = block.Element(Ns + "inputVariables")!.Elements(Ns + "variable").ToList();
        Assert.Equal(inputs.Split('|'), actualInputs.Select(v => v.Attribute("formalParameter")?.Value).ToArray());
        Assert.All(actualInputs, v => Assert.NotNull(v.Element(Ns + "connectionPointIn")));

        var actualOutputs = block.Element(Ns + "outputVariables")!.Elements(Ns + "variable").ToList();
        Assert.Equal(outputs.Split('|'), actualOutputs.Select(v => v.Attribute("formalParameter")?.Value).ToArray());
        Assert.All(actualOutputs, v => Assert.NotNull(v.Element(Ns + "connectionPointOut")));
    }

    // ---- 6. interface ----------------------------------------------------------------------------------------------

    [Fact]
    public void Groups_interface_variables_into_plcopen_var_blocks()
    {
        var doc = Write(Sample(), Variables(), Stable()).LoadXml();
        var groups = doc.Descendants(Ns + "pou").Single().Element(Ns + "interface")!.Elements().ToList();

        Assert.Equal(["inputVars", "outputVars", "localVars", "localVars"], groups.Select(g => g.Name.LocalName).ToArray());
        Assert.Null(groups[2].Attribute("constant"));
        Assert.Equal("true", groups[3].Attribute("constant")?.Value);

        static string[] Names(XElement group) =>
            group.Elements(Ns + "variable").Select(v => v.Attribute("name")?.Value).ToArray();

        Assert.Equal(["Start", "Stop", "Ack", "Limit"], Names(groups[0]));
        Assert.Equal(["Motor", "Fan", "Full", "Lamp"], Names(groups[1]));
        Assert.Equal(["Count", "T1", "T2", "T3", "C1", "C2", "C3", "RS1", "PLCmcp_Cmp_N4_cmp"], Names(groups[2])); // Internal + Instance + the synthetic Compare flag
        Assert.Equal(["Speed"], Names(groups[3]));

        // Variable child order: type → initialValue? → documentation?; constants keep their initial value.
        var speed = groups[3].Elements(Ns + "variable").Single();
        Assert.Equal(["INT", "initialValue"], speed.Elements().Select(e => e.Name.LocalName).ToArray());
        Assert.Equal("1500", speed.Element(Ns + "initialValue")!.Element(Ns + "simpleValue")!.Attribute("value")?.Value);

        var count = groups[2].Elements(Ns + "variable").Single(v => v.Attribute("name")?.Value == "Count");
        Assert.Equal(["INT"], count.Elements().Select(e => e.Name.LocalName).ToArray());

        // FB instance types become derived types.
        var t1 = groups[2].Elements(Ns + "variable").Single(v => v.Attribute("name")?.Value == "T1");
        Assert.Equal("TON", t1.Element(Ns + "derived")!.Attribute("name")?.Value);
    }

    // ---- 7. determinism ---------------------------------------------------------------------------------------------

    [Fact]
    public void Is_deterministic_for_a_fixed_creation_time()
    {
        var first = Write(Sample(), Variables(), Stable());
        var second = Write(Sample(), Variables(), Stable());
        Assert.Equal(first.Xml, second.Xml);
        Assert.Equal(first.Sha256, second.Sha256);

        var shifted = Write(Sample(), Variables(), Stable() with { CreationDateTime = new DateTime(2026, 5, 4, 12, 0, 0, DateTimeKind.Utc) });
        Assert.NotEqual(first.Sha256, shifted.Sha256);

        // The reported hash is exactly the SHA-256 of the UTF-8-no-BOM payload, lowercase hex.
        Assert.Equal(LadderArtifactWriter.Sha256Hex(first.Xml), first.Sha256);
    }

    // ---- 8. file output ---------------------------------------------------------------------------------------------

    [Fact]
    public void WriteFile_emits_utf8_no_bom_artifact_with_matching_hash()
    {
        var directory = Path.Combine(Path.GetTempPath(), "plcopen-writer-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var artifact = new PlcopenLdWriter().WriteFile(Sample(), Variables(), directory, "out/PLC.xml", Stable());

            Assert.Equal(PlcopenLdWriter.ArtifactKind, artifact.Kind);
            Assert.Equal("out/PLC.xml", artifact.RelativePath);
            var path = Path.Combine(directory, "out", "PLC.xml");
            Assert.True(File.Exists(path));

            var bytes = File.ReadAllBytes(path);
            Assert.Equal(bytes.Length, artifact.ByteLength);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "output must not carry a UTF-8 BOM");
            var text = File.ReadAllText(path);
            Assert.DoesNotContain('\r', text); // LF line endings only
            Assert.Equal(LadderArtifactWriter.Sha256Hex(text), artifact.Sha256);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // ---- 9. unsupported elements ------------------------------------------------------------------------------------

    [Fact]
    public void Rejects_unsupported_elements_with_error_diagnostics()
    {
        var net = Net("N1", null,
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            Contact("c1", "Start"),
            new NormallyOpenContact { Id = "ghost" }, // contact without variable
            Coil("m", "Motor"),
            new VendorInstruction { Id = "vend", Vendor = "Omron", InstructionCode = "KEEP", Operands = ["Motor"] }
        ],
        [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "m")]);

        var result = Write(Program(net), Variables(), Stable());
        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "BD-PLCOPEN-001");
        Assert.Contains(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "BD-PLCOPEN-002");
        Assert.All(result.Diagnostics.Where(d => d.Code is "BD-PLCOPEN-001" or "BD-PLCOPEN-002"), d => Assert.Equal("N1", d.NetworkId));

        var doc = result.LoadXml();
        Assert.Single(doc.Descendants(Ns + "contact")); // ghost was not emitted
        Assert.Single(doc.Descendants(Ns + "coil"));
        Assert.Empty(doc.Descendants(Ns + "block")); // VendorInstruction was not emitted
    }

    // ---- 10. broken connections -------------------------------------------------------------------------------------

    [Fact]
    public void Drops_broken_connections_with_warning_diagnostics()
    {
        var net = Net("N1", null,
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            Contact("c1", "Start"), Coil("m", "Motor")
        ],
        [Edge("m", "c1"), Edge("c1", LadderNetwork.RightRailId)]); // coil has no Out; the right rail takes nothing

        var result = Write(Program(net), Variables(), Stable());
        var warnings = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Warning && d.Code == "BD-PLCOPEN-003").ToList();
        Assert.Equal(2, warnings.Count);

        var doc = result.LoadXml();
        var motor = doc.Descendants(Ns + "coil").Single();
        Assert.Empty(motor.Element(Ns + "connectionPointIn")!.Elements()); // dropped → no refs
        Assert.Empty(doc.Descendants(Ns + "connection")
            .Where(c => (long)c.Attribute("refLocalId")! == PlcopenLdWriter.RightRailLocalId));
    }

    // ---- 11. Compare lowering ---------------------------------------------------------------------------------------

    [Fact]
    public void Emits_compare_as_flag_block_contact_and_interface_variable()
    {
        var net = Net("N4", null,
        [
            PowerRailLeft.Create(), PowerRailRight.Create(),
            Contact("c1", "Run"),
            new Compare { Id = "cmp", Operator = "GE", OperandA = "Count", OperandB = "Limit" },
            Coil("r", "CompareOut")
        ],
        [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "cmp"), Edge("cmp", "r")]);

        var result = Write(Program(net), Variables(), Stable());
        var info = result.Diagnostics.Single(d => d.Severity == DiagnosticSeverity.Info);
        Assert.Equal("BD-PLCOPEN-005", info.Code);
        Assert.Equal("N4", info.NetworkId);
        Assert.Equal("cmp", info.ElementId);

        const string flag = "PLCmcp_Cmp_N4_cmp"; // prefix + network id + element id (both IEC-safe here)
        var declared = result.InterfaceVariables.Single(v => v.Name == flag);
        Assert.Equal("BOOL", declared.DataType);
        Assert.Equal(VariableKind.Internal, declared.Kind);

        var doc = result.LoadXml();
        var ge = doc.Descendants(Ns + "block").Single(b => b.Attribute("typeName")?.Value == "GE");
        Assert.Null(ge.Attribute("instanceName"));
        var operands = ge.Element(Ns + "inputVariables")!.Elements(Ns + "variable").ToList();
        Assert.Equal("Count", ElementWithId(doc, InRefs(operands.Single(v => v.Attribute("formalParameter")?.Value == "IN1")).Single()).Element(Ns + "expression")?.Value);
        Assert.Equal("Limit", ElementWithId(doc, InRefs(operands.Single(v => v.Attribute("formalParameter")?.Value == "IN2")).Single()).Element(Ns + "expression")?.Value);

        var outVariable = doc.Descendants(Ns + "outVariable").Single();
        Assert.Equal(flag, outVariable.Element(Ns + "expression")?.Value);
        var writeBack = outVariable.Element(Ns + "connectionPointIn")!.Element(Ns + "connection")!;
        Assert.Equal((long)ge.Attribute("localId")!, (long)writeBack.Attribute("refLocalId")!);
        Assert.Equal("OUT", writeBack.Attribute("formalParameter")?.Value);

        // The power flow reads the flag through a plain contact.
        var flagContact = ContactOf(doc, flag);
        Assert.Equal(new[] { (long)ContactOf(doc, "Run").Attribute("localId")! }, InRefs(flagContact));
    }

    // ---- 12. whole-sample structural invariants ---------------------------------------------------------------------

    [Fact]
    public void Emits_whole_sample_with_unique_resolvable_local_ids()
    {
        var result = Write(Sample(), Variables(), Stable());
        Assert.True(result.HasErrors);

        // Exactly four findings on the full sample: the Compare info (005), the VendorInstruction error (001) and
        // two dropped block-output power edges (003 — Wave-0 writers do not route power out of timer/counter blocks).
        Assert.Equal(4, result.Diagnostics.Count);
        Assert.Single(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Code == "BD-PLCOPEN-001");
        Assert.Single(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Info && d.Code == "BD-PLCOPEN-005");
        Assert.Equal(2, result.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Warning && d.Code == "BD-PLCOPEN-003"));

        var doc = result.LoadXml();
        var ided = doc.Descendants().Where(e => e.Attribute("localId") is not null).ToList();
        var ids = ided.Select(e => (long)e.Attribute("localId")!).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count()); // localIds are unique across the WHOLE POU

        var idSet = ids.ToHashSet();
        Assert.All(doc.Descendants(Ns + "connection"), c => Assert.Contains((long)c.Attribute("refLocalId")!, idSet));

        var left = doc.Descendants(Ns + "leftPowerRail").ToList();
        Assert.Single(left);
        Assert.Equal(PlcopenLdWriter.LeftRailLocalId, (long)left[0].Attribute("localId")!);
        var right = doc.Descendants(Ns + "rightPowerRail").ToList();
        Assert.Single(right);
        Assert.Equal(PlcopenLdWriter.RightRailLocalId, (long)right[0].Attribute("localId")!);

        // Network comments and rung comments travel in comment boxes (xhtml:p).
        Assert.Contains(doc.Descendants(Xh + "p"), p => p.Value == "N5 misc instructions");
        Assert.Contains(doc.Descendants(Xh + "p"), p => p.Value == "Start / stop with seal-in");
    }

    // ---- 13. schema guard -------------------------------------------------------------------------------------------

    [Fact]
    public void Warns_on_ir_schema_version_mismatch()
    {
        var program = Sample() with { SchemaVersion = "0.9" };
        var result = Write(program, Variables(), Stable());

        Assert.Equal(5, result.Diagnostics.Count); // 007 + the four baseline findings (001, 003 × 2, 005)
        Assert.Contains(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Warning && d.Code == "BD-PLCOPEN-007");

        var baseline = Write(Sample(), Variables(), Stable());
        Assert.DoesNotContain(baseline.Diagnostics, d => d.Code == "BD-PLCOPEN-007");
    }
}
