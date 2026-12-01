using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Builder;
using PlcMcp.Engineering.Ladder.Layout;
using PlcMcp.Engineering.Ladder.Rendering;
using Xunit;

namespace PlcMcp.Engineering.Tests.Integration;

/// <summary>
/// End-to-end tests of the only supported render pipeline: ladder IR (produced by the shared builder) →
/// <see cref="LadderGridLayout"/> (geometry contract) → <see cref="LadderSvgRenderer"/> (drawing) → SVG document.
/// <para>
/// They pin the things the two halves must agree on and that neither half can prove alone: the wire geometry the
/// layout emits is drawn verbatim, every IR element stays addressable by id in the markup, parallel branches really
/// end up on distinct rows, block/timer labels survive the layout's label indirection, several networks stack without
/// overlap, hostile text stays valid XML, and the whole thing stays deterministic.
/// </para>
/// </summary>
public class LadderRenderIntegrationTests
{
    private static readonly XNamespace Svg = LadderSvgRenderer.SvgNamespace;

    // ---- fixtures -------------------------------------------------------------------------------------

    private static LadderConnection Flow(string from, string to)
        => new(from, LadderElement.OutPort, to, LadderElement.InPort);

    private static LadderNetwork Network(
        string id,
        IReadOnlyList<LadderElement> elements,
        IReadOnlyList<LadderConnection>? connections = null,
        IReadOnlyList<string>? requirementIds = null,
        string? title = null,
        string? comment = null)
        => new(id, title, comment, elements, connections ?? [], requirementIds ?? []);

    /// <summary>The production pipeline: IR → shared grid layout → SVG.</summary>
    private static string RenderThroughLayout(LadderProgram program, LadderSvgOptions? options = null)
        => LadderSvgRenderer.Render(LadderGridLayout.Layout(program), options);

    private static XDocument Parse(string svg) => XDocument.Parse(svg);

    private static string ClassOf(XElement element) => (string?)element.Attribute("class") ?? string.Empty;

    private static IReadOnlyList<XElement> NetworkGroups(XDocument document)
        => document.Descendants(Svg + "g").Where(g => ClassOf(g) == "ladder-network").ToList();

    private static IReadOnlyList<XElement> ElementGroups(XElement container)
        => container.Descendants(Svg + "g")
            .Where(g => ClassOf(g).StartsWith("ladder-element ", StringComparison.Ordinal))
            .ToList();

    private static XElement ElementGroup(XElement network, string elementId)
        => Assert.Single(ElementGroups(network), g => (string?)g.Attribute("data-element-id") == elementId);

    private static IReadOnlyList<XElement> Wires(XElement network)
        => network.Descendants(Svg + "polyline").Where(p => ClassOf(p) == "ladder-wire").ToList();

    private static IReadOnlyList<(double X, double Y)> PointList(XElement polyline)
    {
        var raw = (string?)polyline.Attribute("points") ?? string.Empty;
        return raw.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair =>
            {
                var parts = pair.Split(',');
                Assert.Equal(2, parts.Length);
                return (double.Parse(parts[0], CultureInfo.InvariantCulture),
                        double.Parse(parts[1], CultureInfo.InvariantCulture));
            })
            .ToList();
    }

    private static double Attr(XElement element, string name)
        => double.Parse((string?)element.Attribute(name) ?? string.Empty, CultureInfo.InvariantCulture);

    /// <summary>Asserts that no two element rectangles of a laid out network intersect, and that nothing leaves the viewBox.</summary>
    private static void AssertGeometryIsSane(RenderedNetwork network)
    {
        for (var i = 0; i < network.Elements.Count; i++)
        {
            var a = network.Elements[i];
            Assert.True(a.X >= 0 && a.Y >= 0, $"'{a.Id}' starts outside the viewBox.");
            Assert.True(a.X + a.Width <= network.Width + 0.001, $"'{a.Id}' exceeds the viewBox width.");
            Assert.True(a.Y + a.Height <= network.Height + 0.001, $"'{a.Id}' exceeds the viewBox height.");

            for (var j = i + 1; j < network.Elements.Count; j++)
            {
                var b = network.Elements[j];
                var overlapX = Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X);
                var overlapY = Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y);
                Assert.False(overlapX > 0.001 && overlapY > 0.001,
                    $"'{a.Id}' overlaps '{b.Id}' in the laid out model.");
            }
        }
    }

    // ---- series chain through the builder -------------------------------------------------------------

    [Fact]
    public void BuilderSeriesChain_LayoutAndSvgAgreeOnElementsWiresAndOrder()
    {
        var program = LadderProgramBuilder
            .Create("P-INT-SERIES", "Series chain")
            .AddNetwork("N1", "Start/stop", "Seal-in rung", "R1")
            .WithLeftRail()
            .AddContact("C1", "Start", ContactForm.NormallyOpen, "start pb", "R1")
            .AddContact("C2", "Stop", ContactForm.NormallyClosed)
            .AddCoil("K1", "Run")
            .Build();

        var model = LadderGridLayout.Layout(program);
        var network = Assert.Single(model.Networks);
        AssertGeometryIsSane(network);
        Assert.Equal(3, network.Wires.Count);

        var svg = LadderSvgRenderer.Render(model);
        var document = Parse(svg);
        var rendered = Assert.Single(NetworkGroups(document));
        Assert.Equal("N1", (string?)rendered.Attribute("data-network-id"));

        // Every IR element (both rails included) is addressable by its IR id.
        Assert.Equal(
            new[] { "RAIL_L", "C1", "C2", "K1", "RAIL_R" }.OrderBy(id => id, StringComparer.Ordinal),
            ElementGroups(rendered).Select(g => (string?)g.Attribute("data-element-id") ?? string.Empty).OrderBy(id => id, StringComparer.Ordinal));

        // Document order is the layout's left-to-right, top-to-bottom order (rails last).
        var contactXs = new[] { "C1", "C2" }
            .Select(id => Attr(ElementGroup(rendered, id).Descendants(Svg + "line").First(), "x1"))
            .ToList();
        Assert.True(contactXs[0] < contactXs[1], "C1 must be left of C2 inside the drawn group.");

        // The renderer draws the layout's wire polylines verbatim: same count, same vertices.
        var drawn = Wires(rendered);
        Assert.Equal(network.Wires.Count, drawn.Count);
        var expected = network.Wires.Select(w => WithIndex(w.Points)).ToList();
        var actual = drawn.Select(PointList).ToList();
        foreach (var wire in expected)
        {
            Assert.Contains(actual, candidate => PointsEqual(wire, candidate));
        }

        // Contact symbol, coil symbol, rails and the element text all made it into the markup.
        Assert.Equal(2, rendered.Descendants(Svg + "line").Count(l => ClassOf(l) == "ladder-contact-bar") / 2);
        Assert.Single(rendered.Descendants(Svg + "circle"), c => ClassOf(c) == "ladder-coil");
        Assert.Equal(2, rendered.Descendants(Svg + "line").Count(l => ClassOf(l) == "ladder-rail"));
        Assert.Contains(">Start<", svg);
        Assert.Contains(">Stop<", svg);
        Assert.Contains(">Run<", svg);
        Assert.Contains("data-requirements=\"R1\"", svg);
    }

    private static List<(double X, double Y)> WithIndex(IReadOnlyList<RenderPoint> points)
        => points.Select(p => (p.X, p.Y)).ToList();

    private static bool PointsEqual(IReadOnlyList<(double X, double Y)> a, IReadOnlyList<(double X, double Y)> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (Math.Abs(a[i].X - b[i].X) > 0.01 || Math.Abs(a[i].Y - b[i].Y) > 0.01) return false;
        }
        return true;
    }

    // ---- parallel branches ----------------------------------------------------------------------------

    [Fact]
    public void ParallelBranches_StackOnDistinctRowsAndProduceElbows()
    {
        var program = LadderTemplates.StartStopLatch();
        var model = LadderGridLayout.Layout(program);
        var network = Assert.Single(model.Networks);
        AssertGeometryIsSane(network);

        RenderedElement Cell(string id) => network.Elements.Single(e => e.Id == id);

        // Branch 1 is the Start/Stop path, branch 2 the seal-in contact: one column, two rows.
        Assert.Equal(Cell("S1").X, Cell("S3").X, 3);
        Assert.Equal(LadderRenderModel.RowHeight, Cell("S3").Y - Cell("S1").Y, 3);
        // The join lands right of both alternatives and keeps the row of the first one.
        Assert.True(Cell("K1").X > Cell("S2").X && Cell("K1").X > Cell("S3").X);
        Assert.Equal(Cell("S1").Y, Cell("K1").Y, 3);
        Assert.Equal(2, network.RowCount);
        // The seal-in branch drops a row, so at least one wire needs an elbow.
        Assert.Contains(network.Wires, w => w.Points.Count == 4);

        var svg = LadderSvgRenderer.Render(model);
        var rendered = Assert.Single(NetworkGroups(Parse(svg)));

        // The two alternatives are drawn at different heights: the layout row difference survives into the SVG.
        double BarY(string id) => Attr(ElementGroup(rendered, id).Descendants(Svg + "line").First(), "y1");
        Assert.Equal(LadderRenderModel.RowHeight, BarY("S3") - BarY("S1"), 1);

        // Every layout wire, elbows included, is present in the document with the same vertices.
        var drawn = Wires(rendered).Select(PointList).ToList();
        foreach (var wire in network.Wires)
        {
            Assert.Contains(drawn, candidate => PointsEqual(WithIndex(wire.Points), candidate));
        }

        // Branch wires cross the row gap: at least one drawn polyline must be non-straight.
        Assert.Contains(Wires(rendered), p => PointList(p).Count == 4);
        Assert.Contains(">Run<", svg);
    }

    // ---- timer / block elements -----------------------------------------------------------------------

    [Fact]
    public void TimerAndDataBlocks_KeepInstancePresetAndOperandsInTheMarkup()
    {
        var program = LadderProgramBuilder
            .Create("P-INT-BLOCKS", "Blocks")
            .AddNetwork("N1", "Timer", "TON fed by Enable")
            .WithLeftRail()
            .AddContact("C1", "Enable")
            .AddTimer("T1", "Ton1", "T#3s")
            .AddNetwork("N2", "Data blocks", null)
            .WithLeftRail()
            .AddCompare("CMP1", "GE", "Cnt1.CV", "10")
            .AddMove("MV1", "1", "State")
            .WithLeftRail()
            .AddContact("C2", "Pulse")
            .AddArithmetic("AR1", "ADD", "A", "B", "Sum")
            .WithLeftRail()
            .AddContact("C3", "Trigger")
            .AddFunctionBlockCall("FB1", "RS", "Rs1", new Dictionary<string, string> { ["S"] = "Set" })
            .WithLeftRail()
            .AddContact("C4", "Vendor")
            .AddVendorInstruction("V1", "Mitsubishi", "PLS", ["M10"])
            .Build();

        var model = LadderGridLayout.Layout(program);
        Assert.Equal(2, model.Networks.Count);
        foreach (var network in model.Networks) AssertGeometryIsSane(network);

        var svg = RenderThroughLayout(program);
        var document = Parse(svg);
        var groups = NetworkGroups(document);
        Assert.Equal(2, groups.Count);

        // Layout labels/sublabels (not IR class names) are what the drawing shows.
        Assert.Contains("data-kind=\"TimerOn\"", svg);
        Assert.Contains(">Ton1<", svg);
        Assert.Contains(">T#3s<", svg);
        Assert.Contains(">Cnt1.CV GE 10<", svg);
        Assert.Contains(">State<", svg);   // Move label = target
        Assert.Contains(">1<", svg);       // Move sub-label = source
        Assert.Contains(">Sum<", svg);
        Assert.Contains(">A ADD B<", svg);
        Assert.Contains(">Rs1<", svg);
        Assert.Contains(">RS<", svg);      // FunctionBlockCall sub-label = block type
        Assert.Contains(">PLS<", svg);
        Assert.Contains(">M10<", svg);
        Assert.Equal(6, groups.Sum(g => g.Descendants(Svg + "rect").Count(r => ClassOf(r) == "ladder-block")));

        // Timer/compare are not contacts: no contact bars for them, but each is a block box.
        var timer = ElementGroup(groups[0], "T1");
        Assert.Contains(timer.Descendants(Svg + "rect"), r => ClassOf(r) == "ladder-block");
        Assert.DoesNotContain(timer.Descendants(Svg + "line"), l => ClassOf(l) == "ladder-contact-bar");
    }

    // ---- multiple networks ----------------------------------------------------------------------------

    [Fact]
    public void MultipleNetworks_StackInIrOrderWithoutOverlap()
    {
        var program = new LadderProgram("P-INT-MULTI", "Three rungs",
        [
            Network("N1",
                [PowerRailLeft.Create(), new NormallyOpenContact { Id = "C1", Variable = "A" }, new OutputCoil { Id = "K1", Variable = "X" }, PowerRailRight.Create()],
                [Flow("RAIL_L", "C1"), Flow("C1", "K1")]),
            Network("N2",
                [PowerRailLeft.Create(), new NormallyOpenContact { Id = "C2", Variable = "B" }, new OutputCoil { Id = "K2", Variable = "Y" }, PowerRailRight.Create()],
                [Flow("RAIL_L", "C2"), Flow("C2", "K2")]),
            Network("N3",
                [PowerRailLeft.Create(), new NormallyClosedContact { Id = "C3", Variable = "C" }, new OutputCoil { Id = "K3", Variable = "Z" }, PowerRailRight.Create()],
                [Flow("RAIL_L", "C3"), Flow("C3", "K3")])
        ]);

        var model = LadderGridLayout.Layout(program);
        var options = LadderSvgOptions.Default;
        var svg = LadderSvgRenderer.Render(model, options);
        var document = Parse(svg);
        var groups = NetworkGroups(document);

        Assert.Equal(3, groups.Count);
        Assert.Equal(new[] { "N1", "N2", "N3" },
            groups.Select(g => (string?)g.Attribute("data-network-id")));

        // Each network gets its own translate; the offsets are the running sum of heights plus the gap.
        var expectedOffset = 0d;
        for (var i = 0; i < groups.Count; i++)
        {
            Assert.Equal($"translate(0,{expectedOffset.ToString("0.##", CultureInfo.InvariantCulture)})",
                (string?)groups[i].Attribute("transform"));
            expectedOffset += model.Networks[i].Height + options.NetworkGap;
        }

        // The canvas is tall enough for the last network and wide enough for the widest one.
        var root = document.Root!;
        var expectedHeight = model.Networks.Sum(n => n.Height) + options.NetworkGap * (model.Networks.Count - 1);
        Assert.Equal(Math.Max(expectedHeight, 64), Attr(root, "height"), 2);
        Assert.Equal(Math.Max(model.Networks.Max(n => n.Width), 160), Attr(root, "width"), 2);

        // No element of a network may fall outside the vertical band of its own network group.
        for (var i = 0; i < groups.Count; i++)
        {
            foreach (var group in ElementGroups(groups[i]))
            {
                var y = Attr(group.Descendants(Svg + "line").First(), "y1");
                Assert.InRange(y, 0, model.Networks[i].Height);
            }
        }

        Assert.All(groups, g => Assert.Equal(2, g.Descendants(Svg + "line").Count(l => ClassOf(l) == "ladder-rail")));
        Assert.Contains(">X<", svg);
        Assert.Contains(">Z<", svg);
    }

    // ---- hostile text ---------------------------------------------------------------------------------

    [Fact]
    public void EscapedText_SurvivesLayoutAndRenderAsWellFormedXml()
    {
        const string title = "A & B \"quoted\" <tag>";
        const string comment = "don't <break> & 'escape'";
        var program = new LadderProgram("P-INT-ESCAPE", title,
        [
            Network("N 1", [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C&1", Variable = "A&B<C>\"D\"" },
                new RungComment { Id = "CM1", Text = "note <b> & 'q'" },
                new OutputCoil { Id = "K1", Variable = "Run" },
                PowerRailRight.Create()
            ],
            [Flow("RAIL_L", "C&1"), Flow("C&1", "K1")],
            title: "Rung <1> & \"2\"",
            comment: comment)
        ]);

        var model = LadderGridLayout.Layout(program);
        var network = Assert.Single(model.Networks);
        Assert.Equal("C&1", network.Elements.Single(e => e.Id == "C&1").Id);
        Assert.Equal("A&B<C>\"D\"", network.Elements.Single(e => e.Id == "C&1").Label);
        Assert.Equal("note <b> & 'q'", network.Elements.Single(e => e.Id == "CM1").Label);
        AssertGeometryIsSane(network);

        var svg = LadderSvgRenderer.Render(model);
        var document = Parse(svg);

        // Raw markup is escaped...
        Assert.Contains("A&amp;B&lt;C&gt;", svg);
        Assert.DoesNotContain("A&B<C>", svg);
        Assert.DoesNotContain("<tag>", svg);

        // ...and the parsed document carries the original strings back.
        var texts = document.DescendantNodes().OfType<XText>().Select(t => t.Value).ToList();
        Assert.Contains(title, texts);
        Assert.Contains(comment, texts);
        Assert.Contains("Rung <1> & \"2\"", texts);
        Assert.Contains("A&B<C>\"D\"", texts);
        Assert.Contains("note <b> & 'q'", texts);

        // The hostile element id is still traceable, with a legal XML id.
        var group = ElementGroup(Assert.Single(NetworkGroups(document)), "C&1");
        Assert.Equal("C&1", (string?)group.Attribute("data-element-id"));
        Assert.DoesNotContain('&', (string)group.Attribute("id")!);
    }

    // ---- well-formedness and id traceability ----------------------------------------------------------

    [Fact]
    public void Svg_IsWellFormedAndEveryIrElementIsTraceable()
    {
        var programs = new[]
        {
            LadderTemplates.StartStopLatch(),
            LadderTemplates.TimerDelayOn(),
            LadderTemplates.CounterBatch()
        };

        foreach (var program in programs)
        {
            var model = LadderGridLayout.Layout(program);
            var svg = LadderSvgRenderer.Render(model);
            var document = Parse(svg);
            Assert.Equal("svg", document.Root!.Name.LocalName);
            Assert.Equal(LadderSvgRenderer.SvgNamespace, document.Root.Name.NamespaceName);

            var groups = NetworkGroups(document);
            Assert.Equal(program.Networks.Count, groups.Count);

            // Element ids are unique document-wide and follow the documented prefix scheme.
            var elementGroupIds = groups.SelectMany(ElementGroups).Select(g => (string?)g.Attribute("id") ?? string.Empty).ToList();
            Assert.Equal(elementGroupIds.Count, elementGroupIds.Distinct(StringComparer.Ordinal).Count());
            Assert.All(elementGroupIds, id => Assert.StartsWith("ld-", id));
            var networkIds = groups.Select(g => (string?)g.Attribute("id") ?? string.Empty).ToList();
            Assert.Equal(networkIds.Count, networkIds.Distinct(StringComparer.Ordinal).Count());

            // Every IR element of every network is reachable from the markup through data-element-id,
            // and its IR requirement ids survive.
            for (var i = 0; i < groups.Count; i++)
            {
                var ir = program.Networks[i];
                var group = groups[i];
                Assert.Equal(ir.Id, (string?)group.Attribute("data-network-id"));
                foreach (var element in ir.Elements)
                {
                    var rendered = ElementGroup(group, element.Id);
                    Assert.Equal(LadderIrSchema.KindOf(element), (string?)rendered.Attribute("data-kind"));
                    if (element.SourceRequirementIds.Count > 0)
                    {
                        Assert.Equal(string.Join(" ", element.SourceRequirementIds),
                            (string?)rendered.Attribute("data-requirements"));
                    }
                }
                Assert.Equal(ir.Elements.Count, ElementGroups(group).Count);
            }

            // No NaN / Infinity ever reaches an attribute, and every numeric attribute parses.
            foreach (var attribute in new[] { "x", "y", "x1", "y1", "x2", "y2", "width", "height", "cx", "cy", "r", "stroke-width" })
            {
                foreach (var element in document.Descendants())
                {
                    var value = (string?)element.Attribute(attribute);
                    if (value is null) continue;
                    var parsed = double.Parse(value, CultureInfo.InvariantCulture);
                    Assert.True(double.IsFinite(parsed), $"{attribute}=\"{value}\" is not finite.");
                }
            }
            Assert.DoesNotContain("NaN", svg);
            Assert.DoesNotContain("Infinity", svg);
        }
    }

    // ---- determinism ----------------------------------------------------------------------------------

    [Fact]
    public void SameIr_AlwaysProducesTheSameLayoutAndTheSameSvg()
    {
        var program = LadderTemplates.CounterBatch();

        var first = RenderThroughLayout(program);
        var second = RenderThroughLayout(program);
        Assert.Equal(first, second);

        // Fresh layout instances and an independent model produce the same document too.
        var model = new LadderGridLayout().Build(program);
        Assert.Equal(first, LadderSvgRenderer.Render(model));
        Assert.Equal(JsonSerializer.Serialize(model), JsonSerializer.Serialize(LadderGridLayout.Layout(program)));
        Parse(first);
    }

    // ---- the existing render entry points -------------------------------------------------------------

    [Fact]
    public void ExistingRenderEntryPoints_StayUsableOnTheirOwn()
    {
        var program = LadderTemplates.TimerDelayOn();

        // 1. IR only: the built-in simplified layout behind Render(LadderProgram).
        var simplified = LadderSvgRenderer.Render(program);
        var simplifiedDocument = Parse(simplified);
        Assert.Equal(program.Networks.Count, NetworkGroups(simplifiedDocument).Count);
        Assert.Contains(">Ton1<", simplified);

        // 2. Caller-supplied geometry: Render(LadderRenderModel) draws exactly the coordinates it is given,
        //    and every option is honoured. This is the seam the shared layout plugs into.
        var model = LadderGridLayout.Layout(program);
        var options = new LadderSvgOptions
        {
            IdPrefix = "ladder",
            IncludeBackground = false,
            NetworkGap = 20,
            StrokeWidth = 2
        };
        var rendered = LadderSvgRenderer.Render(model, options);
        var document = Parse(rendered);

        Assert.DoesNotContain("ladder-background", rendered);
        Assert.All(NetworkGroups(document), g => Assert.StartsWith("ladder-", (string?)g.Attribute("id")));
        Assert.All(document.Descendants(Svg + "g").Where(g => ClassOf(g).StartsWith("ladder-element ", StringComparison.Ordinal)),
            g => Assert.StartsWith("ladder-", (string?)g.Attribute("id")));

        // Geometry is taken from the model, not recomputed: the first wire starts where the layout put it.
        var firstWire = model.Networks[0].Wires[0];
        var drawnFirst = Wires(NetworkGroups(document)[0])[0];
        Assert.True(PointsEqual(WithIndex(firstWire.Points), PointList(drawnFirst)));

        // The two networks sit NetworkGap apart.
        var groups = NetworkGroups(document);
        var expectedOffset = model.Networks[0].Height + options.NetworkGap;
        Assert.Equal($"translate(0,{expectedOffset.ToString("0.##", CultureInfo.InvariantCulture)})",
            (string?)groups[1].Attribute("transform"));
    }

    // ---- degenerate networks --------------------------------------------------------------------------

    [Fact]
    public void CommentOnlyNetwork_StaysInsideTheViewBox()
    {
        var program = new LadderProgram("P-INT-NOTES", "Notes only",
        [
            Network("N-notes", [
                PowerRailLeft.Create(),
                new RungComment { Id = "CM1", Text = "first note" },
                new RungComment { Id = "CM2", Text = "second note" },
                PowerRailRight.Create()
            ])
        ]);

        var model = LadderGridLayout.Layout(program);
        var network = Assert.Single(model.Networks);

        // The rails still span one content row below the comment band, so the viewBox must cover them.
        Assert.True(network.RowCount >= 3, $"expected the comment band plus a content row, got {network.RowCount} rows.");
        AssertGeometryIsSane(network);

        var svg = LadderSvgRenderer.Render(model);
        var document = Parse(svg);
        var group = Assert.Single(NetworkGroups(document));
        foreach (var rail in group.Descendants(Svg + "line").Where(l => ClassOf(l) == "ladder-rail"))
        {
            Assert.InRange(Attr(rail, "y1"), 0, network.Height);
            Assert.InRange(Attr(rail, "y2"), 0, network.Height);
        }
        Assert.Contains(">first note<", svg);
        Assert.Contains(">second note<", svg);
    }

    // ---- header band (network title / comment vs. rung content) ----------------------------------------

    [Fact]
    public void NetworkTitleAndComment_NeverOverlapRungElements()
    {
        var program = LadderTemplates.StartStopLatch();
        var model = LadderGridLayout.Layout(program);
        var network = Assert.Single(model.Networks);
        Assert.False(string.IsNullOrWhiteSpace(network.Title));
        Assert.False(string.IsNullOrWhiteSpace(network.Comment));

        var svg = LadderSvgRenderer.Render(model);
        var document = Parse(svg);
        var group = Assert.Single(NetworkGroups(document));

        var titleBand = group.Descendants(Svg + "text")
            .Where(t => ClassOf(t) is "ladder-network-title" or "ladder-network-comment")
            .ToList();
        Assert.Equal(2, titleBand.Count);
        var headerBottom = titleBand.Max(t => Attr(t, "y"));

        // The renderer paints the title/comment in the network's top band; rung content must start below it.
        var topMostElement = network.Elements.Min(e => e.Y);
        Assert.True(topMostElement > headerBottom,
            $"rung content starts at y={topMostElement}, but the network header is drawn down to y={headerBottom}.");
        AssertGeometryIsSane(network);
    }
}
