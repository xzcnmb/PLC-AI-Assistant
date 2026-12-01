using System.Xml.Linq;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Rendering;
using Xunit;

namespace PlcMcp.Engineering.Tests.Ladder;

/// <summary>
/// Locks the standalone SVG renderer contract: every element id and label shows up in the markup, both power rails are
/// drawn, the output is always well-formed XML with finite numbers only, and the very same input yields the very same
/// string (no clock, no RNG, no Guid, no hash-order dependence).
/// </summary>
public class LadderSvgRendererTests
{
    private static LadderConnection Wire(string from, string to)
        => new(from, LadderElement.OutPort, to, LadderElement.InPort);

    /// <summary>A program that uses every one of the 22 IR element kinds across four networks.</summary>
    private static LadderProgram TypicalProgram() => new(
        "P100", "Conveyor interlock",
        [
            new LadderNetwork("N1", "Start/stop seal-in", "Runs while Start is pressed and Stop is not",
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C1", Variable = "Start", SourceRequirementIds = ["R1"], Comment = "start pb" },
                    new NormallyClosedContact { Id = "C2", Variable = "Stop" },
                    new OutputCoil { Id = "K1", Variable = "Run" },
                    new OutputCoil { Id = "K2", Variable = "RunLamp" },
                    PowerRailRight.Create()
                ],
                [
                    Wire(LadderNetwork.LeftRailId, "C1"),
                    Wire("C1", "C2"),
                    Wire("C2", "K1"),
                    Wire(LadderNetwork.LeftRailId, "K2")
                ],
                ["R1"]),

            new LadderNetwork("N2", "Timer", null,
                [
                    PowerRailLeft.Create(),
                    new Compare { Id = "CMP1", Operator = "GT", OperandA = "Cnt1.CV", OperandB = "3" },
                    new TimerOn { Id = "T1", Preset = "T#3s", Instance = "Ton1" },
                    new TimerOff { Id = "T2", Preset = "T#500ms", Instance = "Tof1" },
                    new TimerPulse { Id = "T3", Preset = "T#1m30s", Instance = "Tp1" },
                    PowerRailRight.Create()
                ],
                [
                    Wire(LadderNetwork.LeftRailId, "CMP1"),
                    Wire("CMP1", "T1"),
                    Wire(LadderNetwork.LeftRailId, "T2"),
                    Wire(LadderNetwork.LeftRailId, "T3")
                ],
                []),

            new LadderNetwork("N3", "Counters", null,
                [
                    PowerRailLeft.Create(),
                    new CounterUp { Id = "CN1", Instance = "Cnt1", Preset = "5", Reset = "Reset" },
                    new CounterDown { Id = "CN2", Instance = "Cnt2", Preset = "3", Load = "Load" },
                    new CounterUpDown { Id = "CN3", Instance = "Cnt3", Preset = "10", CountDown = "Down", Reset = "Reset", Load = "Load" },
                    PowerRailRight.Create()
                ],
                [
                    Wire(LadderNetwork.LeftRailId, "CN1"),
                    Wire(LadderNetwork.LeftRailId, "CN2"),
                    Wire(LadderNetwork.LeftRailId, "CN3")
                ],
                []),

            new LadderNetwork("N4", "Data and vendor blocks", null,
                [
                    PowerRailLeft.Create(),
                    new PositiveEdgeContact { Id = "P1", Variable = "Pulse" },
                    new NegativeEdgeContact { Id = "F1", Variable = "Pulse" },
                    new SetCoil { Id = "S1", Variable = "Latched" },
                    new ResetCoil { Id = "R1C", Variable = "Latched" },
                    new NegatedCoil { Id = "N1C", Variable = "Inverted" },
                    new Move { Id = "MV1", Source = "1", Target = "Done" },
                    new Arithmetic { Id = "AR1", Operator = "ADD", OperandA = "A", OperandB = "B", Target = "Sum" },
                    new FunctionBlockCall
                    {
                        Id = "FB1",
                        BlockType = "RS",
                        Instance = "Rs1",
                        Arguments = new Dictionary<string, string> { ["S"] = "Set", ["R1"] = "Reset" }
                    },
                    new VendorInstruction { Id = "V1", Vendor = "Mitsubishi", InstructionCode = "PLS", Operands = ["M10"] },
                    new RungComment { Id = "CM1", Text = "latch must be reset by hand" },
                    PowerRailRight.Create()
                ],
                [
                    Wire(LadderNetwork.LeftRailId, "P1"),
                    Wire("P1", "S1"),
                    Wire(LadderNetwork.LeftRailId, "F1"),
                    Wire("F1", "R1C"),
                    Wire(LadderNetwork.LeftRailId, "N1C"),
                    Wire(LadderNetwork.LeftRailId, "MV1"),
                    Wire(LadderNetwork.LeftRailId, "AR1"),
                    Wire(LadderNetwork.LeftRailId, "FB1"),
                    Wire(LadderNetwork.LeftRailId, "V1")
                ],
                [])
        ]);

    private static string RenderTypical() => LadderSvgRenderer.Render(TypicalProgram());

    [Fact]
    public void Render_TypicalProgram_ContainsElementIdsAndLabels()
    {
        var svg = RenderTypical();

        Assert.StartsWith("<?xml", svg);
        Assert.Contains("<svg xmlns=\"http://www.w3.org/2000/svg\"", svg);
        Assert.EndsWith("</svg>\n", svg);

        // Every element is addressable by both its stable SVG id and its IR id.
        Assert.Contains("id=\"ld-N1-C1\"", svg);
        Assert.Contains("data-element-id=\"C1\"", svg);
        Assert.Contains("data-element-id=\"T1\"", svg);
        Assert.Contains("data-element-id=\"CN3\"", svg);
        Assert.Contains("data-element-id=\"RAIL_L\"", svg);
        Assert.Contains("data-element-id=\"RAIL_R\"", svg);

        // Text labels: contact/coil variables, timer/counter instances, comment text.
        Assert.Contains(">Start<", svg);
        Assert.Contains(">Stop<", svg);
        Assert.Contains(">Run<", svg);
        Assert.Contains(">Ton1<", svg);
        Assert.Contains(">Cnt1<", svg);
        Assert.Contains(">latch must be reset by hand<", svg);
        Assert.Contains(">Cnt1.CV &gt; 3<", svg);

        // Coil qualifiers for set/reset and the negation slash.
        Assert.Contains(">S<", svg);
        Assert.Contains(">R<", svg);
        Assert.Contains("ladder-coil-negation", svg);

        // Requirement traceability survives into the markup.
        Assert.Contains("data-requirements=\"R1\"", svg);
    }

    [Fact]
    public void Render_TypicalProgram_DrawsEveryElementKind()
    {
        var svg = RenderTypical();

        foreach (var kind in LadderIrSchema.ElementTypes.Keys)
        {
            Assert.Contains("data-kind=\"" + kind + "\"", svg);
        }
    }

    [Fact]
    public void Render_TypicalProgram_DrawsRailsContactsCoilsBlocksAndWires()
    {
        var svg = RenderTypical();

        Assert.Contains("class=\"ladder-rail\"", svg);
        Assert.Contains("class=\"ladder-contact-bar\"", svg);
        Assert.Contains("class=\"ladder-contact-slash\"", svg);
        Assert.Contains("class=\"ladder-coil\"", svg);
        Assert.Contains("class=\"ladder-block\"", svg);
        Assert.Contains("class=\"ladder-wire\"", svg);
        Assert.Contains("class=\"ladder-network-title\"", svg);
        Assert.Contains(">Start/stop seal-in<", svg);
    }

    [Fact]
    public void Render_IsDeterministic()
    {
        var first = LadderSvgRenderer.Render(TypicalProgram());
        var second = LadderSvgRenderer.Render(TypicalProgram());

        Assert.Equal(first, second);

        // Same layout model rendered twice must also be byte-identical.
        var model = LadderSvgSimplifiedLayout.Layout(TypicalProgram());
        Assert.Equal(LadderSvgRenderer.Render(model), LadderSvgRenderer.Render(model));
    }

    [Fact]
    public void Render_TypicalProgram_IsWellFormedXml()
    {
        var document = XDocument.Parse(RenderTypical());

        Assert.Equal("svg", document.Root!.Name.LocalName);
        Assert.Contains(document.Root.Elements(), element => element.Name.LocalName == "g");
    }

    [Fact]
    public void Render_NeverEmitsNaNOrInfinity()
    {
        Assert.DoesNotContain("NaN", RenderTypical());
        Assert.DoesNotContain("Infinity", RenderTypical());
    }

    [Fact]
    public void Render_EmptyProgram_ProducesMinimalDocument()
    {
        var svg = LadderSvgRenderer.Render(new LadderProgram("P-empty", null, []));

        Assert.Contains("<svg xmlns=\"http://www.w3.org/2000/svg\"", svg);
        Assert.DoesNotContain("<g class=\"ladder-network\"", svg);
        Assert.DoesNotContain("NaN", svg);
        XDocument.Parse(svg);
    }

    [Fact]
    public void Render_EmptyNetwork_StillDrawsBothPowerRails()
    {
        var program = new LadderProgram("P-empty-network", "Empty", [new LadderNetwork("N0", null, null, [], [], [])]);
        var svg = LadderSvgRenderer.Render(program);

        Assert.Contains("data-element-id=\"RAIL_L\"", svg);
        Assert.Contains("data-element-id=\"RAIL_R\"", svg);
        Assert.Contains("class=\"ladder-rail\"", svg);
        XDocument.Parse(svg);
    }

    [Fact]
    public void Render_SingleContactProgram_DrawsContactAndRails()
    {
        var program = new LadderProgram("P-single", "One contact",
        [
            new LadderNetwork("N1", null, null,
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C1", Variable = "X0" },
                    PowerRailRight.Create()
                ],
                [Wire(LadderNetwork.LeftRailId, "C1")],
                [])
        ]);

        var svg = LadderSvgRenderer.Render(program);

        Assert.Contains("data-element-id=\"C1\"", svg);
        Assert.Contains(">X0<", svg);
        Assert.Contains("data-element-id=\"RAIL_L\"", svg);
        Assert.Contains("data-element-id=\"RAIL_R\"", svg);
        Assert.Contains("class=\"ladder-wire\"", svg);
        Assert.DoesNotContain("NaN", svg);
        XDocument.Parse(svg);
    }

    [Fact]
    public void Render_CyclicGraph_DoesNotHangAndStaysDeterministic()
    {
        var program = new LadderProgram("P-cycle", "Cycle",
        [
            new LadderNetwork("N1", null, null,
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C1", Variable = "A" },
                    new NormallyOpenContact { Id = "C2", Variable = "B" },
                    new OutputCoil { Id = "K1", Variable = "Out" },
                    PowerRailRight.Create()
                ],
                [
                    Wire(LadderNetwork.LeftRailId, "C1"),
                    Wire("C1", "C2"),
                    Wire("C2", "C1"), // cycle back into C1
                    Wire("C2", "K1")
                ],
                [])
        ]);

        var first = LadderSvgRenderer.Render(program);
        var second = LadderSvgRenderer.Render(program);

        Assert.Equal(first, second);
        Assert.Contains("data-element-id=\"K1\"", first);
        XDocument.Parse(first);
    }

    [Fact]
    public void Render_DegenerateModel_SanitisesNonFiniteGeometry()
    {
        var model = new LadderRenderModel("P-degenerate", "Degenerate",
        [
            new RenderedNetwork("N-deg", "Bad geometry", null, 1, 1, double.NaN, double.PositiveInfinity,
                [
                    new RenderedElement("C1", nameof(NormallyOpenContact), double.NaN, double.NegativeInfinity,
                        double.PositiveInfinity, 24, "Start", null, []),
                    new RenderedElement("K1", nameof(OutputCoil), 100, 20, 44, 24, "Run", null, [])
                ],
                [
                    new RenderedWire([new RenderPoint(double.NaN, 0), new RenderPoint(double.PositiveInfinity, double.NaN)], null)
                ],
                [])
        ]);

        var svg = LadderSvgRenderer.Render(model);

        Assert.DoesNotContain("NaN", svg);
        Assert.DoesNotContain("Infinity", svg);
        Assert.Contains("data-element-id=\"C1\"", svg);
        XDocument.Parse(svg);
    }

    [Fact]
    public void Render_GivenLayoutModel_RendersCallerGeometryAsIs()
    {
        // The renderer must consume any LadderRenderModel; this is the seam the shared layout engine plugs into.
        var model = new LadderRenderModel("P-model", "Model",
        [
            new RenderedNetwork("N1", "Hand laid out", "no IR involved", 1, 2, 300, 120,
                [
                    new RenderedElement("X1", nameof(NormallyClosedContact), 40, 50, 44, 24, "Limit", "sw", ["R9"]),
                    new RenderedElement("X2", nameof(SetCoil), 140, 50, 44, 24, "Latch", null, [])
                ],
                [new RenderedWire([new RenderPoint(84, 62), new RenderPoint(140, 62)], null)],
                ["R9"])
        ]);

        var svg = LadderSvgRenderer.Render(model);

        Assert.Contains("data-network-id=\"N1\"", svg);
        Assert.Contains("data-element-id=\"X1\"", svg);
        Assert.Contains("data-element-id=\"X2\"", svg);
        Assert.Contains("points=\"84,62 140,62\"", svg);
        Assert.Contains(">Limit<", svg);
        Assert.Contains("data-requirements=\"R9\"", svg);
        XDocument.Parse(svg);
    }

    [Fact]
    public void Render_EscapesXmlSpecialCharacters()
    {
        var program = new LadderProgram("P-escape", "A & B",
        [
            new LadderNetwork("N1", "A & B \"quoted\"", null,
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C&1", Variable = "A&B<C>" },
                    PowerRailRight.Create()
                ],
                [],
                [])
        ]);

        var svg = LadderSvgRenderer.Render(program);

        Assert.Contains("A&amp;B&lt;C&gt;", svg);
        Assert.DoesNotContain("A&B<C>", svg);

        var document = XDocument.Parse(svg);
        Assert.Contains(document.DescendantNodes().OfType<XText>(), text => text.Value == "A&B<C>");
    }

    [Fact]
    public void Render_DuplicateElementIds_GetDeterministicallyDistinctGroupIds()
    {
        var program = new LadderProgram("P-duplicate", null,
        [
            new LadderNetwork("N1", null, null,
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C1", Variable = "A" },
                    new NormallyOpenContact { Id = "C1", Variable = "B" },
                    PowerRailRight.Create()
                ],
                [Wire(LadderNetwork.LeftRailId, "C1")],
                [])
        ]);

        var svg = LadderSvgRenderer.Render(program);

        Assert.Contains("id=\"ld-N1-C1\"", svg);
        Assert.Contains("id=\"ld-N1-C1-1\"", svg);
        Assert.Equal(svg, LadderSvgRenderer.Render(program));
    }

    [Fact]
    public void Render_CustomOptions_AreHonoured()
    {
        var options = new LadderSvgOptions { IdPrefix = "x", IncludeBackground = false, FontSize = 10 };
        var svg = LadderSvgRenderer.Render(TypicalProgram(), options);

        Assert.Contains("id=\"x-N1-C1\"", svg);
        Assert.DoesNotContain("ladder-background", svg);
        Assert.Equal(svg, LadderSvgRenderer.Render(TypicalProgram(), options));
    }
}
