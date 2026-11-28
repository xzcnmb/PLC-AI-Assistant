using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Planning;
using PlcMcp.Engineering.Plcopen;

namespace PlcMcp.Engineering.Tests;

public sealed class PlcopenLdExporterTests
{
    private static readonly XNamespace Ns = PlcopenTc6Schema.Namespace;
    private static readonly PlcopenLdExporter Exporter = new();

    [Fact]
    public void Exports_official_schema_valid_LD_with_declarations_and_honest_evidence()
    {
        var result = Exporter.Export(Simple(), Variables());
        AssertSuccess(result);
        var xml = XDocument.Parse(result.Xml!);
        Assert.Single(xml.Descendants(Ns + "LD"));
        Assert.Empty(xml.Descendants(Ns + "ST"));
        Assert.Equal("1", xml.Descendants(Ns + "ld").Single().Element(Ns + "scaling")!.Attribute("x")!.Value);
        Assert.Equal(2, xml.Descendants(Ns + "type").Count(e => e.Element(Ns + "BOOL") is not null));
        Assert.False(result.IsVendorNative);
        Assert.Equal("not_run", result.VendorCompile);
        Assert.True(result.SchemaValidated);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(result.Xml!))).ToLowerInvariant(), result.Sha256);
        Assert.Empty(PlcopenTc6Schema.Validate(result.Xml));
    }

    [Theory]
    [InlineData(LadderElementKind.OutputCoil, "none")]
    [InlineData(LadderElementKind.SetCoil, "set")]
    [InlineData(LadderElementKind.ResetCoil, "reset")]
    public void Coil_storage_is_exact(LadderElementKind kind, string storage)
    {
        var result = Exporter.Export(Simple(coilKind: kind), Variables());
        AssertSuccess(result);
        Assert.Equal(storage, XDocument.Parse(result.Xml!).Descendants(Ns + "coil").Single().Attribute("storage")!.Value);
    }

    [Theory]
    [InlineData(LadderElementKind.NormallyOpenContact, false)]
    [InlineData(LadderElementKind.NormallyClosedContact, true)]
    public void Contact_polarity_is_exact(LadderElementKind kind, bool negated)
    {
        var result = Exporter.Export(Simple(contactKind: kind), Variables());
        AssertSuccess(result);
        Assert.Equal(negated.ToString().ToLowerInvariant(), XDocument.Parse(result.Xml!).Descendants(Ns + "contact").Single().Attribute("negated")!.Value);
    }

    [Fact]
    public void Nested_parallel_wiring_preserves_boolean_truth_table_and_has_no_dangling_references()
    {
        var project = new EngineeringProject { ProjectId = "p", Name = "p", Variables = Variables("A", "B", "C", "D", "Y"), Requirements = new[] { new EngineeringRequirement { Id = "REQ-1" } } };
        var request = new DeterministicGenerationRequest("branch", new[]
        {
            new LogicRungSpecification("r", "parallel", "(A OR (B AND C)) AND NOT D", "Y", LadderElementKind.OutputCoil, new[] { "REQ-1" })
        });
        var generated = DeterministicLogicGenerator.GenerateLadder(project, request);
        Assert.True(generated.Success, string.Join(";", generated.Diagnostics));
        var result = Exporter.Export(generated.Program, project.Variables);
        AssertSuccess(result);
        var xml = XDocument.Parse(result.Xml!);
        var ld = xml.Descendants(Ns + "LD").Single();
        var ids = ld.Elements().Select(e => e.Attribute("localId")!.Value).ToHashSet();
        Assert.Equal(ld.Elements().Count(), ids.Count);
        Assert.All(ld.Descendants(Ns + "connection"), c => Assert.Contains(c.Attribute("refLocalId")!.Value, ids));
        Assert.Contains(ld.Descendants(Ns + "connectionPointIn"), p => p.Elements(Ns + "connection").Count() == 2);
        for (int bits = 0; bits < 16; bits++)
        {
            var values = new Dictionary<string, bool> { ["A"] = (bits & 1) != 0, ["B"] = (bits & 2) != 0, ["C"] = (bits & 4) != 0, ["D"] = (bits & 8) != 0, ["Y"] = false };
            EvaluateXml(ld, values);
            Assert.Equal((values["A"] || values["B"] && values["C"]) && !values["D"], values["Y"]);
        }
    }

    [Fact]
    public void Output_is_deterministic_across_cultures_variable_order_and_wire_order()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var a = Exporter.Export(Simple(), Variables());
            var p = Simple();
            var n = p.Networks[0];
            p = new LadderProgram { ProgramId = p.ProgramId, Networks = new[] { new LadderNetwork { Id = n.Id, Nodes = n.Nodes, Connections = n.Connections.Reverse().ToArray() } } };
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var b = Exporter.Export(p, Variables().Reverse().ToArray());
            AssertSuccess(a); AssertSuccess(b);
            Assert.Equal(a.Xml, b.Xml);
            Assert.Equal(a.Sha256, b.Sha256);
            Assert.Contains("1970-01-01T00:00:00Z", a.Xml);
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    [Fact]
    public void Trace_comments_are_escaped_and_preserved_for_variables_networks_and_nodes()
    {
        var p = Simple();
        var n = p.Networks[0];
        var contact = new LadderNode { Id = "a", Kind = LadderElementKind.NormallyOpenContact, Variable = "A", Comment = "<operator> & \"review\"", SourceRequirementIds = new[] { "REQ-2", "REQ-1" } };
        p = new LadderProgram { ProgramId = p.ProgramId, Networks = new[] { new LadderNetwork { Id = n.Id, Title = "网络", Comment = "说明 <&>", Nodes = new[] { n.Nodes[0], contact, n.Nodes[2], n.Nodes[3] }, Connections = n.Connections } } };
        var variables = new[] { new EngineeringVariable { Symbol = "A", DataType = PlcDataType.Bool, Comment = "input <&>", SourceRequirementIds = new[] { "REQ-0" } }, Variables()[1] };
        var result = Exporter.Export(p, variables);
        AssertSuccess(result);
        var text = XDocument.Parse(result.Xml!).Root!.Value;
        foreach (string expected in new[] { "REQ-0", "REQ-1", "REQ-2", "网络", "说明 <&>", "<operator> & \"review\"", "input <&>" }) Assert.Contains(expected, text);
        Assert.Contains("&lt;operator&gt;", result.Xml);
    }

    [Fact]
    public void Variable_direction_initial_value_retain_and_canonical_case_are_preserved()
    {
        var variables = new[]
        {
            new EngineeringVariable { Symbol = "a", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input, InitialValue = JsonSerializer.SerializeToElement(true) },
            new EngineeringVariable { Symbol = "y", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output, Retain = true, InitialValue = JsonSerializer.SerializeToElement(false) }
        };
        var result = Exporter.Export(Simple(), variables);
        AssertSuccess(result);
        var xml = XDocument.Parse(result.Xml!);
        Assert.Equal("a", xml.Descendants(Ns + "contact").Single().Element(Ns + "variable")!.Value);
        Assert.Equal("true", xml.Descendants(Ns + "inputVars").Single().Descendants(Ns + "simpleValue").Single().Attribute("value")!.Value);
        Assert.Equal("true", xml.Descendants(Ns + "outputVars").Single().Attribute("retain")!.Value);
        Assert.Equal("y", xml.Descendants(Ns + "outputVars").Single().Element(Ns + "variable")!.Attribute("name")!.Value);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2000)]
    [InlineData(3600000)]
    public void Ton_has_unconditional_standard_instance_IN_PT_Q_ET_and_explicit_Q_writeback(int preset)
    {
        var result = Exporter.Export(Timer(preset.ToString(CultureInfo.InvariantCulture)), Variables());
        AssertSuccess(result);
        var xml = XDocument.Parse(result.Xml!);
        var block = xml.Descendants(Ns + "block").Single();
        Assert.Equal("TON", block.Attribute("typeName")!.Value);
        string instance = block.Attribute("instanceName")!.Value;
        var declaration = xml.Descendants(Ns + "localVars").Elements(Ns + "variable").Single(v => (string?)v.Attribute("name") == instance);
        Assert.Equal("TON", declaration.Element(Ns + "type")!.Element(Ns + "derived")!.Attribute("name")!.Value);
        Assert.Equal("false", declaration.Parent!.Attribute("retain")!.Value);
        Assert.Equal(new[] { "IN", "PT" }, block.Element(Ns + "inputVariables")!.Elements().Select(v => v.Attribute("formalParameter")!.Value));
        Assert.Equal(new[] { "Q", "ET" }, block.Element(Ns + "outputVariables")!.Elements().Select(v => v.Attribute("formalParameter")!.Value));
        Assert.DoesNotContain(block.Descendants(), e => (string?)e.Attribute("formalParameter") is "EN" or "ENO");
        Assert.Equal($"T#{preset}ms", xml.Descendants(Ns + "inVariable").Single().Element(Ns + "expression")!.Value);
        var coil = xml.Descendants(Ns + "coil").Single();
        Assert.Equal("Y", coil.Element(Ns + "variable")!.Value);
        Assert.Equal(block.Attribute("localId")!.Value, coil.Descendants(Ns + "connection").Single().Attribute("refLocalId")!.Value);
        Assert.Equal("Q", coil.Descendants(Ns + "connection").Single().Attribute("formalParameter")!.Value);
        Assert.True(int.Parse(coil.Attribute("executionOrderId")!.Value) > int.Parse(block.Attribute("executionOrderId")!.Value));
    }

    [Fact]
    public void Generated_timers_and_boolean_networks_export_together_in_scan_order()
    {
        var project = new EngineeringProject { ProjectId = "p", Name = "p", Variables = Variables("A", "Y", "Z"), Requirements = new[] { new EngineeringRequirement { Id = "REQ-TIMER" } } };
        var generated = DeterministicLogicGenerator.GenerateLadder(project, new DeterministicGenerationRequest("DelayProgram", new[] { new LogicRungSpecification("r2", "Consume Q", "Y", "Z", LadderElementKind.OutputCoil, new[] { "REQ-TIMER" }) })
        {
            Timers = new[] { new LogicTimerOnSpecification("r1", "Delay", "A", "StartDelay", "Y", 2000, new[] { "REQ-TIMER" }) }
        });
        Assert.True(generated.Success, string.Join(";", generated.Diagnostics));
        var result = Exporter.Export(generated.Program, project.Variables);
        AssertSuccess(result);
        var xml = XDocument.Parse(result.Xml!);
        var writeQ = xml.Descendants(Ns + "coil").Single(e => e.Element(Ns + "variable")!.Value == "Y");
        var readQ = xml.Descendants(Ns + "contact").Single(e => e.Element(Ns + "variable")!.Value == "Y");
        Assert.True(int.Parse(writeQ.Attribute("executionOrderId")!.Value) < int.Parse(readQ.Attribute("executionOrderId")!.Value));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("3600001")]
    [InlineData("1.5")]
    [InlineData("T#2s")]
    [InlineData("")]
    public void Invalid_ton_presets_are_refused(string preset) => AssertFailure(Exporter.Export(Timer(preset), Variables()), "E_PLCOPEN_TON_PRESET");

    [Theory]
    [InlineData("ET")]
    [InlineData("PT")]
    [InlineData("unknown")]
    public void Ton_numeric_or_unknown_pin_is_not_silently_booleanized(string pin)
    {
        var p = Timer("20"); var n = p.Networks[0];
        var wires = n.Connections.Select(c => c.SourceNodeId == "timer" ? c with { SourcePortId = pin } : c).ToArray();
        AssertFailure(Exporter.Export(WithNetwork(n.Nodes, wires), Variables()), "E_PLCOPEN_PORT");
    }

    [Theory]
    [InlineData(LadderElementKind.TimerOff)]
    [InlineData(LadderElementKind.TimerPulse)]
    [InlineData(LadderElementKind.CounterUp)]
    [InlineData(LadderElementKind.NegatedCoil)]
    [InlineData(LadderElementKind.PositiveEdgeContact)]
    [InlineData(LadderElementKind.FunctionBlockCall)]
    [InlineData(LadderElementKind.VendorInstruction)]
    [InlineData((LadderElementKind)999)]
    public void Unsupported_nodes_are_rejected(LadderElementKind kind)
    {
        var p = Simple(); var n = p.Networks[0];
        AssertFailure(Exporter.Export(WithNetwork(new[] { n.Nodes[0], new LadderNode { Id = "a", Kind = kind, Variable = "A" }, n.Nodes[2], n.Nodes[3] }, n.Connections), Variables()), "E_PLCOPEN_UNSUPPORTED_NODE");
    }

    [Fact]
    public void Unknown_variables_and_input_writes_are_rejected()
    {
        AssertFailure(Exporter.Export(Simple(), Variables("A")), "E_PLCOPEN_UNKNOWN_VARIABLE");
        AssertFailure(Exporter.Export(Simple(), new[] { Variables()[0], new EngineeringVariable { Symbol = "Y", Direction = EngineeringVariableDirection.Input } }), "E_PLCOPEN_INPUT_WRITE");
    }

    [Fact]
    public void Bad_cycles_orphan_nodes_duplicate_edges_and_unknown_ports_are_refused()
    {
        var n = Simple().Networks[0];
        AssertFailure(Exporter.Export(WithNetwork(n.Nodes, n.Connections.Append(new LadderConnection("cycle", "a", "out", "a", "in")).ToArray()), Variables()), "E_PLCOPEN_TOPOLOGY");
        AssertFailure(Exporter.Export(WithNetwork(n.Nodes.Append(Node("orphan", LadderElementKind.NormallyOpenContact, "A")).ToArray(), n.Connections), Variables()), "E_PLCOPEN_TOPOLOGY");
        AssertFailure(Exporter.Export(WithNetwork(n.Nodes, n.Connections.Append(n.Connections[0] with { Id = "duplicate" }).ToArray()), Variables()), "E_PLCOPEN_DUPLICATE_WIRE");
        AssertFailure(Exporter.Export(WithNetwork(n.Nodes, n.Connections.Select((c, i) => i == 0 ? c with { TargetPortId = "no-such-pin" } : c).ToArray()), Variables()), "E_PLCOPEN_PORT");
    }

    [Fact]
    public void Unknown_node_duplicate_ID_and_wrong_declared_direction_are_refused()
    {
        var n = Simple().Networks[0];
        AssertFailure(Exporter.Export(WithNetwork(n.Nodes, n.Connections.Select((c, i) => i == 0 ? c with { SourceNodeId = "missing" } : c).ToArray()), Variables()), "E_PLCOPEN_UNKNOWN_NODE");
        AssertFailure(Exporter.Export(WithNetwork(n.Nodes.Append(n.Nodes[1]).ToArray(), n.Connections), Variables()), "E_PLCOPEN_DUPLICATE_ID");
        var contact = new LadderNode { Id = "a", Kind = LadderElementKind.NormallyOpenContact, Variable = "A", Ports = new[] { new LadderPort("in", "out"), new LadderPort("out", "out") } };
        AssertFailure(Exporter.Export(WithNetwork(new[] { n.Nodes[0], contact, n.Nodes[2], n.Nodes[3] }, n.Connections), Variables()), "E_PLCOPEN_PORT");
    }

    [Fact]
    public void Terminal_ton_boundary_and_unknown_parameters_are_explicit_errors()
    {
        var n = Simple().Networks[0];
        var timer = new LadderNode { Id = "a", Kind = LadderElementKind.TimerOn, Variable = "A", Parameters = new Dictionary<string, string> { ["presetMs"] = "20" } };
        AssertFailure(Exporter.Export(WithNetwork(new[] { n.Nodes[0], timer, n.Nodes[2], n.Nodes[3] }, n.Connections), Variables()), "E_PLCOPEN_TON_TOPOLOGY");
        var contact = new LadderNode { Id = "a", Kind = LadderElementKind.NormallyOpenContact, Variable = "A", Parameters = new Dictionary<string, string> { ["ignored"] = "must fail" } };
        AssertFailure(Exporter.Export(WithNetwork(new[] { n.Nodes[0], contact, n.Nodes[2], n.Nodes[3] }, n.Connections), Variables()), "E_PLCOPEN_PARAMETERS");
    }

    [Fact]
    public void Invalid_variables_nulls_and_non_BOOL_data_do_not_throw_or_export_partial_XML()
    {
        AssertFailure(Exporter.Export(null, Variables()), "E_PLCOPEN_REQUIRED");
        AssertFailure(Exporter.Export(Simple(), null), "E_PLCOPEN_REQUIRED");
        AssertFailure(Exporter.Export(Simple(), new[] { Variables()[0], Variables()[1], Variables()[1] }), "E_PLCOPEN_DUPLICATE_VARIABLE");
        AssertFailure(Exporter.Export(Simple(), new[] { new EngineeringVariable { Symbol = "A", DataType = PlcDataType.Int32 }, Variables()[1] }), "E_PLCOPEN_VARIABLE_TYPE");
        AssertFailure(Exporter.Export(Simple(), new[] { new EngineeringVariable { Symbol = "A", InitialValue = JsonSerializer.SerializeToElement(1) }, Variables()[1] }), "E_PLCOPEN_INITIAL_VALUE");
        AssertFailure(Exporter.Export(new LadderProgram { ProgramId = "p", Networks = null! }, Variables()), "E_PLCOPEN_NULL");
        AssertFailure(Exporter.Export(WithNetwork(new LadderNode[] { null! }, Array.Empty<LadderConnection>()), Variables()), "E_PLCOPEN_NULL");
    }

    [Theory]
    [InlineData("AND")]
    [InlineData("bad.name")]
    [InlineData("bad-name")]
    [InlineData("1bad")]
    [InlineData("two__underlines")]
    public void Invalid_IEC_identifiers_are_rejected(string symbol)
        => AssertFailure(Exporter.Export(Simple(), Variables(symbol, "Y")), "E_PLCOPEN_IDENTIFIER");

    [Fact]
    public void Physical_mapping_is_not_silently_discarded_and_bad_XML_text_is_refused()
    {
        AssertFailure(Exporter.Export(Simple(), new[] { new EngineeringVariable { Symbol = "A", Address = "%IX0.0" }, Variables()[1] }), "E_PLCOPEN_VENDOR_MAPPING");
        AssertFailure(Exporter.Export(Simple(), new[] { new EngineeringVariable { Symbol = "A", Comment = "bad\u0001text" }, Variables()[1] }), "E_PLCOPEN_TEXT");
    }

    [Fact]
    public void Bounded_input_limits_fail_before_graph_expansion()
    {
        var n = Simple().Networks[0];
        AssertFailure(Exporter.Export(new LadderProgram { ProgramId = "p", Networks = Enumerable.Repeat(n, PlcopenLdExportLimits.MaxNetworks + 1).ToArray() }, Variables()), "E_PLCOPEN_LIMIT");
        AssertFailure(Exporter.Export(WithNetwork(Enumerable.Repeat(n.Nodes[0], PlcopenLdExportLimits.MaxNodesPerNetwork + 1).ToArray(), n.Connections), Variables()), "E_PLCOPEN_LIMIT");
        AssertFailure(Exporter.Export(Simple(), Enumerable.Repeat(Variables()[0], PlcopenLdExportLimits.MaxVariables + 1).ToArray()), "E_PLCOPEN_LIMIT");
    }

    [Fact]
    public void One_hundred_complete_networks_fit_without_relaxing_the_other_budgets()
    {
        Assert.Equal(100, PlcopenLdExportLimits.MaxNetworks);
        Assert.Equal(2048, PlcopenLdExportLimits.MaxTotalNodes);
        Assert.Equal(4096, PlcopenLdExportLimits.MaxTotalConnections);
        var n = Simple().Networks[0];
        var networks = Enumerable.Range(0, 100).Select(i => new LadderNetwork
        {
            Id = "network-" + i.ToString("D3", CultureInfo.InvariantCulture),
            Nodes = n.Nodes,
            Connections = n.Connections
        }).ToArray();
        var result = Exporter.Export(new LadderProgram { ProgramId = "hundredNetworks", Networks = networks }, Variables());
        AssertSuccess(result);
        Assert.Equal(100, XDocument.Parse(result.Xml!).Descendants(Ns + "leftPowerRail").Count());
        Assert.Equal(100, XDocument.Parse(result.Xml!).Descendants(Ns + "rightPowerRail").Count());
    }

    [Fact]
    public void Complete_architecture_conveyor_template_lowers_and_exports_all_65_networks_714_nodes()
    {
        // Use the real executable template and lowerer with the same options/trace map as
        // ConveyorWorkflowEndToEndTests. No successful IR nodes are hand-constructed here.
        var requirements = new[]
        {
            ("Normal automatic start", RequirementCategory.Sequence),
            ("Normal stop", RequirementCategory.Sequence),
            ("Overload withdrawal and alarm", RequirementCategory.Interlock),
            ("Startup feedback timeout", RequirementCategory.Timing),
            ("No restart without reset", RequirementCategory.Interlock),
            ("Validated manual reset", RequirementCategory.Alarm),
            ("Exclusive automatic/manual operation", RequirementCategory.Manual),
            ("Ordinary emergency-stop status withdrawal", RequirementCategory.SafetyRelated)
        }.Select((item, index) => new EngineeringRequirement
        {
            Id = "REQ-" + (index + 1).ToString("D3", CultureInfo.InvariantCulture),
            Title = item.Item1, Description = item.Item1, ExpectedBehavior = item.Item1, Category = item.Item2
        }).ToArray();
        var plan = new ControlProjectPlanner().Plan(new ControlProjectPlanRequest(
            ProjectId: "conveyor-architecture-11", ProjectName: "Single motor conveyor", TaskCycleMs: 10,
            Requirements: requirements,
            ConveyorMotorTemplates: new[]
            {
                new ConveyorMotorTemplateOptions(
                    DeviceId: "ConveyorMotor", DeviceName: "Single motor conveyor", SymbolPrefix: "Line",
                    IncludeEmergencyStopStatusInput: true, EmitFaultIndicatorOutput: true,
                    PowerLossPolicy: "cold_start_idle", Executable: true,
                    RequirementTraces: new ConveyorMotorTraceMap(
                        StartStopRequirementIds: new[] { "REQ-001", "REQ-002" },
                        TimeoutRequirementIds: new[] { "REQ-004" },
                        InterlockRequirementIds: new[] { "REQ-003" },
                        FaultResetRequirementIds: new[] { "REQ-005", "REQ-006" },
                        ManualAutoRequirementIds: new[] { "REQ-007" },
                        EmergencyStopRequirementIds: new[] { "REQ-008" }))
            }));
        Assert.False(plan.HasErrors, string.Join("; ", plan.Diagnostics));
        var machine = Assert.Single(plan.Project.StateMachines);
        var lowered = StateMachineLowerer.Lower(plan.Project,
            new StateMachineLoweringRequest(machine.Id, "MAIN", requirements.Select(r => r.Id).ToArray(), "control"));
        Assert.True(lowered.Success, string.Join("; ", lowered.Diagnostics));
        Assert.Equal(65, lowered.Program!.Networks.Count);
        Assert.Equal(714, lowered.Program.Networks.Sum(n => n.Nodes.Count));
        // This is deliberately the selected complete machine IR, not an assertion that the
        // lowerer also compiled the descriptive device/interlock/alarm domain objects.
        Assert.True(lowered.UncompiledObjectCount > 0);
        var result = Exporter.Export(lowered.Program, lowered.Project!.Variables);
        AssertSuccess(result);
        Assert.True(result.SchemaValidated);
        var xml = XDocument.Parse(result.Xml!);
        Assert.Equal(65, xml.Descendants(Ns + "leftPowerRail").Count());
        Assert.Equal(65, xml.Descendants(Ns + "rightPowerRail").Count());
        Assert.Equal(lowered.Program.Networks.SelectMany(n => n.Nodes).Count(n => n.Kind == LadderElementKind.TimerOn), xml.Descendants(Ns + "block").Count());
        Assert.Equal(lowered.Project.Variables.Count, xml.Descendants(Ns + "type").Count(t => t.Element(Ns + "BOOL") is not null));
        var ld = xml.Descendants(Ns + "LD").Single();
        var ids = ld.Elements().Select(e => e.Attribute("localId")!.Value).ToHashSet();
        Assert.Equal(ld.Elements().Count(), ids.Count);
        Assert.All(ld.Descendants(Ns + "connection"), c => Assert.Contains(c.Attribute("refLocalId")!.Value, ids));
        Assert.All(requirements, requirement => Assert.Contains(requirement.Id, result.Xml));
        Assert.All(lowered.Project.Variables, variable => Assert.Null(variable.Address));
        Assert.False(result.IsVendorNative);
        Assert.Equal("not_run", result.VendorCompile);
        Assert.Equal(result.Sha256, Exporter.Export(lowered.Program, lowered.Project.Variables).Sha256);
    }

    [Fact]
    public void Official_validator_rejects_well_formed_but_invalid_XML_and_external_entities()
    {
        Assert.NotEmpty(PlcopenTc6Schema.Validate($"<project xmlns='{Ns}'/>"));
        Assert.NotEmpty(PlcopenTc6Schema.Validate("<wrong/>"));
        Assert.NotEmpty(PlcopenTc6Schema.Validate("<project xmlns='urn:fake-schema'/>"));
        Assert.NotEmpty(PlcopenTc6Schema.Validate($"<!DOCTYPE project [<!ENTITY secret SYSTEM 'file:///does-not-exist'>]><project xmlns='{Ns}'>&secret;</project>"));
        var result = Exporter.Export(Simple(), Variables()); AssertSuccess(result);
        var xml = XDocument.Parse(result.Xml!);
        xml.Descendants(Ns + "contact").Single().Attribute("localId")!.Value = "not-an-integer";
        Assert.Contains(PlcopenTc6Schema.Validate(xml.ToString()), d => d.Code == "E_PLCOPEN_XSD");
    }

    [Fact]
    public void Embedded_schema_bytes_are_the_exact_official_download_not_a_reduced_test_schema()
    {
        using var schema = typeof(PlcopenTc6Schema).Assembly.GetManifestResourceStream(PlcopenTc6Schema.ResourceName);
        Assert.NotNull(schema);
        using var bytes = new MemoryStream(); schema.CopyTo(bytes);
        Assert.Equal(85975, bytes.Length);
        Assert.Equal(PlcopenTc6Schema.SchemaSha256, Convert.ToHexString(SHA256.HashData(bytes.ToArray())).ToLowerInvariant());
    }

    [Fact]
    public void XML_schemaLocation_cannot_replace_the_embedded_schema()
    {
        var result = Exporter.Export(Simple(), Variables()); AssertSuccess(result);
        var xml = XDocument.Parse(result.Xml!);
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        xml.Root!.Add(new XAttribute(xsi + "schemaLocation", Ns.NamespaceName + " http://127.0.0.1:1/must-not-be-resolved.xsd"));
        Assert.Empty(PlcopenTc6Schema.Validate(xml.ToString()));
        xml.Root!.Element(Ns + "fileHeader")!.Remove();
        Assert.Contains(PlcopenTc6Schema.Validate(xml.ToString()), d => d.Code == "E_PLCOPEN_XSD");
    }

    [Fact]
    public void Parsed_TON_XML_resets_on_false_input_and_restarts_without_retaining_elapsed_time()
    {
        var result = Exporter.Export(Timer("20"), Variables()); AssertSuccess(result);
        var ld = XDocument.Parse(result.Xml!).Descendants(Ns + "LD").Single();
        var starts = new Dictionary<string, int>();
        var values = new Dictionary<string, bool> { ["A"] = true, ["Y"] = true };
        foreach (var (time, enabled, expected) in new[] { (0, true, false), (10, true, false), (20, true, true), (30, false, false), (40, true, false), (50, true, false), (60, true, true) })
        {
            values["A"] = enabled; EvaluateXml(ld, values, time, starts);
            Assert.Equal(expected, values["Y"]);
        }
    }

    [Fact]
    public void Reset_and_set_writes_preserve_network_order_and_do_not_clear_on_false_power()
    {
        var set = Simple(coilKind: LadderElementKind.SetCoil).Networks[0];
        var reset = Simple(coilKind: LadderElementKind.ResetCoil).Networks[0];
        var p = new LadderProgram { ProgramId = "setreset", Networks = new[] { set, new LadderNetwork { Id = "second", Nodes = reset.Nodes, Connections = reset.Connections } } };
        var result = Exporter.Export(p, Variables()); AssertSuccess(result);
        var ld = XDocument.Parse(result.Xml!).Descendants(Ns + "LD").Single();
        var values = new Dictionary<string, bool> { ["A"] = true, ["Y"] = false };
        EvaluateXml(ld, values); Assert.False(values["Y"]);
        values["A"] = false; values["Y"] = true;
        EvaluateXml(ld, values); Assert.True(values["Y"]);
    }

    [Fact]
    public void Generated_TON_instances_avoid_user_symbol_collisions_and_do_not_share_state()
    {
        var n = Timer("20").Networks[0];
        var p = new LadderProgram { ProgramId = "twoTimers", Networks = new[] { n, new LadderNetwork { Id = "second", Nodes = n.Nodes, Connections = n.Connections } } };
        var result = Exporter.Export(p, Variables("A", "Y", "PlcMcpTon0001")); AssertSuccess(result);
        Assert.Equal(new[] { "PlcMcpTon0002", "PlcMcpTon0003" }, XDocument.Parse(result.Xml!).Descendants(Ns + "block").Select(b => b.Attribute("instanceName")!.Value));
    }

    [Fact]
    public void Explicit_POU_and_timestamp_options_are_validated_and_normalized_to_UTC()
    {
        var result = Exporter.Export(Simple(), Variables(), new("MotorLogic", new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.FromHours(8))));
        AssertSuccess(result);
        var xml = XDocument.Parse(result.Xml!);
        Assert.Equal("MotorLogic", xml.Descendants(Ns + "pou").Single().Attribute("name")!.Value);
        Assert.Equal("2026-11-29T00:00:00Z", xml.Descendants(Ns + "fileHeader").Single().Attribute("creationDateTime")!.Value);
        AssertFailure(Exporter.Export(Simple(), Variables(), new("bad.pou")), "E_PLCOPEN_IDENTIFIER");
        AssertFailure(Exporter.Export(Simple(), Variables(), new("A")), "E_PLCOPEN_IDENTIFIER");
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result));
        Assert.False(json.RootElement.GetProperty("isVendorNative").GetBoolean());
        Assert.Equal("not_run", json.RootElement.GetProperty("vendorCompile").GetString());
    }

    [Fact]
    public void Annotation_only_comments_are_preserved_but_connected_comments_are_refused()
    {
        var n = Simple().Networks[0];
        var note = new LadderNode { Id = "note", Kind = LadderElementKind.RungComment, Comment = "Review note", SourceRequirementIds = new[] { "REQ-NOTE" } };
        var nodes = n.Nodes.Append(note).ToArray();
        var result = Exporter.Export(WithNetwork(nodes, n.Connections), Variables()); AssertSuccess(result);
        Assert.Contains("REQ-NOTE", result.Xml);
        AssertFailure(Exporter.Export(WithNetwork(nodes, n.Connections.Append(new LadderConnection("note-wire", "a", "out", "note", "in")).ToArray()), Variables()), "E_PLCOPEN_TOPOLOGY");
    }

    [Fact]
    public void Malformed_collections_and_unknown_direction_are_diagnostics_not_exceptions()
    {
        var n = Simple().Networks[0];
        var bad = new LadderNode { Id = "a", Kind = LadderElementKind.NormallyOpenContact, Variable = "A", Ports = null!, SourceRequirementIds = null!, Parameters = null! };
        AssertFailure(Exporter.Export(WithNetwork(new[] { n.Nodes[0], bad, n.Nodes[2], n.Nodes[3] }, n.Connections), Variables()), "E_PLCOPEN_NULL");
        AssertFailure(Exporter.Export(WithNetwork(n.Nodes, n.Connections.Append(null!).ToArray()), Variables()), "E_PLCOPEN_NULL");
        AssertFailure(Exporter.Export(Simple(), new EngineeringVariable[] { null! }), "E_PLCOPEN_NULL");
        AssertFailure(Exporter.Export(Simple(), new[] { new EngineeringVariable { Symbol = "A", Direction = (EngineeringVariableDirection)999 }, Variables()[1] }), "E_PLCOPEN_VARIABLE_DIRECTION");
        AssertFailure(Exporter.Export(new LadderProgram { ProgramId = "p", SchemaVersion = "9.0", Networks = new[] { n } }, Variables()), "E_PLCOPEN_SCHEMA_VERSION");
    }

    private static void AssertSuccess(PlcopenLdExportResult result) => Assert.True(result.Success, string.Join("; ", result.Diagnostics.Select(d => d.Code + ": " + d.Message)));
    private static void AssertFailure(PlcopenLdExportResult result, string code)
    {
        Assert.False(result.Success); Assert.Null(result.Xml); Assert.Null(result.Sha256); Assert.False(result.SchemaValidated);
        Assert.False(result.IsVendorNative); Assert.Equal("not_run", result.VendorCompile);
        Assert.Contains(result.Diagnostics, d => d.Code == code);
    }

    private static EngineeringVariable[] Variables(params string[] symbols) => (symbols.Length == 0 ? new[] { "A", "Y" } : symbols).Select(s => new EngineeringVariable { Symbol = s, DataType = PlcDataType.Bool }).ToArray();
    private static LadderNode Node(string id, LadderElementKind kind, string? variable = null) => new() { Id = id, Kind = kind, Variable = variable };
    private static LadderProgram WithNetwork(IReadOnlyList<LadderNode> nodes, IReadOnlyList<LadderConnection> wires) => new() { ProgramId = "test", Networks = new[] { new LadderNetwork { Id = "n", Nodes = nodes, Connections = wires } } };
    private static LadderProgram Simple(LadderElementKind contactKind = LadderElementKind.NormallyOpenContact, LadderElementKind coilKind = LadderElementKind.OutputCoil) => WithNetwork(
        new[] { Node("l", LadderElementKind.PowerRailLeft), Node("a", contactKind, "A"), Node("y", coilKind, "Y"), Node("r", LadderElementKind.PowerRailRight) },
        new[] { new LadderConnection("w1", "l", "out", "a", "in"), new LadderConnection("w2", "a", "out", "y", "in"), new LadderConnection("w3", "y", "out", "r", "in") });
    private static LadderProgram Timer(string preset) => WithNetwork(
        new[] { Node("l", LadderElementKind.PowerRailLeft), Node("a", LadderElementKind.NormallyOpenContact, "A"), new LadderNode { Id = "timer", Kind = LadderElementKind.TimerOn, Variable = "Y", Parameters = new Dictionary<string, string> { ["presetMs"] = preset }, Ports = new[] { new LadderPort("IN", "in"), new LadderPort("Q", "out") } }, Node("r", LadderElementKind.PowerRailRight) },
        new[] { new LadderConnection("w1", "l", "out", "a", "in"), new LadderConnection("w2", "a", "out", "timer", "IN"), new LadderConnection("w3", "timer", "Q", "r", "in") });

    // Independent XML-level evaluation checks the actual serialized references and polarities.
    private static void EvaluateXml(XElement ld, Dictionary<string, bool> values, int timeMs = 0, Dictionary<string, int>? starts = null)
    {
        var power = new Dictionary<string, bool>();
        var durations = new Dictionary<string, int>();
        starts ??= new();
        bool Input(XElement element) => element.Elements(Ns + "connectionPointIn").Elements(Ns + "connection").Any(c => power[c.Attribute("refLocalId")!.Value + ((string?)c.Attribute("formalParameter") is { } pin ? ":" + pin : "")]);
        foreach (var e in ld.Elements().Where(e => e.Attribute("executionOrderId") is not null).OrderBy(e => int.Parse(e.Attribute("executionOrderId")!.Value)))
        {
            string id = e.Attribute("localId")!.Value;
            if (e.Name == Ns + "inVariable")
            {
                string literal = e.Element(Ns + "expression")!.Value;
                durations[id] = int.Parse(literal[2..^2], CultureInfo.InvariantCulture);
                continue;
            }
            if (e.Name == Ns + "block")
            {
                Assert.Equal("TON", e.Attribute("typeName")!.Value);
                var pins = e.Element(Ns + "inputVariables")!.Elements().ToDictionary(p => p.Attribute("formalParameter")!.Value);
                bool enabled = Input(pins["IN"]);
                int preset = durations[pins["PT"].Descendants(Ns + "connection").Single().Attribute("refLocalId")!.Value];
                string instance = e.Attribute("instanceName")!.Value;
                if (enabled) starts.TryAdd(instance, timeMs); else starts.Remove(instance);
                power[id + ":Q"] = enabled && timeMs - starts[instance] >= preset;
                continue;
            }
            bool input = Input(e);
            string? symbol = e.Element(Ns + "variable")?.Value;
            bool output = e.Name.LocalName switch
            {
                "leftPowerRail" => true,
                "contact" => input && (values[symbol!] != ((string?)e.Attribute("negated") == "true")),
                _ => input
            };
            if (e.Name == Ns + "coil")
            {
                string storage = e.Attribute("storage")!.Value;
                if (storage == "none") values[symbol!] = output;
                else if (input) values[symbol!] = storage == "set";
            }
            power[id] = output;
        }
    }
}
