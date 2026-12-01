using System.Text.Json;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Layout;
using Xunit;

namespace PlcMcp.Engineering.Tests.Ladder;

/// <summary>
/// Locks the geometry contract produced by <see cref="LadderGridLayout"/>: deterministic grid placement, no overlapping
/// element rectangles, one auxiliary row per parallel alternative, and orthogonal wires.
/// </summary>
public class LadderGridLayoutTests
{
    // ---- fixtures ---------------------------------------------------------------------------------

    private static LadderConnection Flow(string from, string to)
        => new(from, LadderElement.OutPort, to, LadderElement.InPort);

    private static LadderNetwork Network(
        string id,
        IReadOnlyList<LadderElement> elements,
        IReadOnlyList<LadderConnection>? connections = null,
        IReadOnlyList<string>? requirementIds = null,
        string? comment = null)
        => new(id, null, comment, elements, connections ?? [], requirementIds ?? []);

    private static LadderProgram Program(params LadderNetwork[] networks) => new("P-LAYOUT", "Layout sample", networks);

    private static RenderedElement Cell(RenderedNetwork network, string id) => network.Elements.Single(e => e.Id == id);

    /// <summary>Asserts the invariants every network must satisfy: no overlapping rectangles and nothing outside the viewBox.</summary>
    private static void AssertGeometryIsSane(RenderedNetwork network)
    {
        var elements = network.Elements;
        for (var i = 0; i < elements.Count; i++)
        {
            var a = elements[i];
            Assert.True(a.Width > 0, $"'{a.Id}' has a non-positive width.");
            Assert.True(a.Height > 0, $"'{a.Id}' has a non-positive height.");
            Assert.True(a.X >= 0 && a.Y >= 0, $"'{a.Id}' starts outside the viewBox.");
            Assert.True(a.X + a.Width <= network.Width + 0.001, $"'{a.Id}' exceeds the viewBox width.");
            Assert.True(a.Y + a.Height <= network.Height + 0.001, $"'{a.Id}' exceeds the viewBox height.");

            for (var j = i + 1; j < elements.Count; j++)
            {
                var b = elements[j];
                var overlapX = Math.Min(a.X + a.Width, b.X + b.Width) - Math.Max(a.X, b.X);
                var overlapY = Math.Min(a.Y + a.Height, b.Y + b.Height) - Math.Max(a.Y, b.Y);
                Assert.False(overlapX > 0.001 && overlapY > 0.001,
                    $"'{a.Id}' [{a.X},{a.Y},{a.Width},{a.Height}] overlaps '{b.Id}' [{b.X},{b.Y},{b.Width},{b.Height}].");
            }
        }
    }

    // ---- series chain -----------------------------------------------------------------------------

    [Fact]
    public void SeriesChain_AdvancesOneColumnPerElementAndStaysOnOneRow()
    {
        var network = Network("N-series",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start", SourceRequirementIds = ["R1"] },
                new NormallyClosedContact { Id = "C2", Variable = "Stop" },
                new PositiveEdgeContact { Id = "C3", Variable = "Pulse" },
                new OutputCoil { Id = "K1", Variable = "Run" },
                PowerRailRight.Create()
            ],
            [Flow("RAIL_L", "C1"), Flow("C1", "C2"), Flow("C2", "C3"), Flow("C3", "K1")]);

        var rendered = new LadderGridLayout().BuildNetwork(network);

        Assert.Equal(1, rendered.RowCount);
        // Column 0 = left rail, 1..4 = the four series elements, 5 = right rail.
        Assert.Equal(6, rendered.ColumnCount);
        Assert.Equal(2 * 8 + 6 * 80d, rendered.Width, 3);
        Assert.Equal(2 * 8 + 1 * 40d, rendered.Height, 3);

        var c1 = Cell(rendered, "C1");
        var c2 = Cell(rendered, "C2");
        var c3 = Cell(rendered, "C3");
        var k1 = Cell(rendered, "K1");

        Assert.True(c1.X < c2.X && c2.X < c3.X && c3.X < k1.X, "series elements must advance one column each");
        Assert.Equal(c1.X + 80, c2.X, 3);
        Assert.Equal(c2.X + 80, c3.X, 3);
        Assert.Equal(c3.X + 80, k1.X, 3);
        Assert.Equal(c1.Y, k1.Y, 3);

        // The left rail is the leftmost element and sits left of the first contact.
        Assert.True(Cell(rendered, "RAIL_L").X < c1.X);
        Assert.True(Cell(rendered, "RAIL_R").X > k1.X);
        Assert.Equal("NormallyOpenContact", c1.Kind);
        Assert.Equal("Start", c1.Label);
        Assert.Equal(["R1"], c1.SourceRequirementIds);

        // One wire per connection, all inside the viewBox.
        Assert.Equal(4, rendered.Wires.Count);
        AssertGeometryIsSane(rendered);
    }

    // ---- parallel branches ------------------------------------------------------------------------

    [Fact]
    public void ParallelBranches_GetAuxiliaryRowsAndNeverOverlap()
    {
        // RAIL_L -> C1 -> { C2 | C3 }; C2 -> K1, C3 -> K1, C3 -> K2 (two alternatives re-converging on K1).
        var network = Network("N-parallel",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Auto" },
                new NormallyOpenContact { Id = "C2", Variable = "Left" },
                new NormallyOpenContact { Id = "C3", Variable = "Right" },
                new OutputCoil { Id = "K1", Variable = "Run" },
                new OutputCoil { Id = "K2", Variable = "Alt" },
                PowerRailRight.Create()
            ],
            [Flow("RAIL_L", "C1"), Flow("C1", "C2"), Flow("C1", "C3"), Flow("C2", "K1"), Flow("C3", "K1"), Flow("C3", "K2")]);

        var rendered = new LadderGridLayout().BuildNetwork(network);

        var c2 = Cell(rendered, "C2");
        var c3 = Cell(rendered, "C3");
        var k1 = Cell(rendered, "K1");
        var k2 = Cell(rendered, "K2");

        // Both alternatives share one column, so they must be on different rows.
        Assert.Equal(c2.X, c3.X, 3);
        Assert.NotEqual(c2.Y, c3.Y);
        Assert.True(c2.Y < c3.Y, "the first IR alternative keeps the lower row");
        Assert.Equal(40, c3.Y - c2.Y, 3);

        // The re-converging coil keeps the row of the first alternative; the second coil stacks below.
        Assert.Equal(c2.Y, k1.Y, 3);
        Assert.Equal(c3.Y, k2.Y, 3);
        Assert.Equal(2, rendered.RowCount);
        // Column 0 rail, 1 C1, 2 the two alternatives, 3 the two coils, 4 right rail.
        Assert.Equal(5, rendered.ColumnCount);
        Assert.Equal(6, rendered.Wires.Count);
        AssertGeometryIsSane(rendered);
    }

    // ---- nested branches --------------------------------------------------------------------------

    [Fact]
    public void NestedBranches_StackWithoutOverlapAndKeepDepth()
    {
        // C1 -> { A1 -> A2 | B1 }; A2 -> M1, B1 -> M1 -> K1
        var network = Network("N-nested",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Enable" },
                new NormallyOpenContact { Id = "A1", Variable = "Inner1" },
                new NormallyOpenContact { Id = "A2", Variable = "Inner2" },
                new NormallyOpenContact { Id = "B1", Variable = "Outer" },
                new NormallyOpenContact { Id = "M1", Variable = "Merge" },
                new OutputCoil { Id = "K1", Variable = "Out" },
                PowerRailRight.Create()
            ],
            [
                Flow("RAIL_L", "C1"), Flow("C1", "A1"), Flow("C1", "B1"), Flow("A1", "A2"),
                Flow("A2", "M1"), Flow("B1", "M1"), Flow("M1", "K1")
            ]);

        var rendered = new LadderGridLayout().BuildNetwork(network);

        var a1 = Cell(rendered, "A1");
        var a2 = Cell(rendered, "A2");
        var b1 = Cell(rendered, "B1");
        var m1 = Cell(rendered, "M1");
        var k1 = Cell(rendered, "K1");

        Assert.Equal(a1.X, b1.X, 3);
        Assert.True(a1.Y < b1.Y);
        Assert.Equal(a1.X + 80, a2.X, 3);          // the inner branch keeps its own series depth
        Assert.Equal(a1.Y, a2.Y, 3);
        Assert.True(m1.X > a2.X && m1.X > b1.X);   // the merge point is right of every branch feeding it
        Assert.Equal(a2.Y, m1.Y, 3);
        Assert.Equal(k1.X, m1.X + 80, 3);
        Assert.Equal(2, rendered.RowCount);
        // Column 0 rail, 1 C1, 2 {A1|B1}, 3 A2, 4 M1, 5 K1, 6 right rail.
        Assert.Equal(7, rendered.ColumnCount);
        AssertGeometryIsSane(rendered);
    }

    // ---- timer / block terminals ------------------------------------------------------------------

    [Fact]
    public void TimerBlock_IsPlacedAsTerminalWithPresetSubLabel()
    {
        var network = Network("N-timer",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new TimerOn { Id = "T1", Preset = "T#3s", Instance = "Ton1" },
                new Compare { Id = "CMP1", Operator = "GT", OperandA = "Cnt1.CV", OperandB = "3" },
                new OutputCoil { Id = "K1", Variable = "Done" },
                PowerRailRight.Create()
            ],
            [Flow("RAIL_L", "C1"), Flow("C1", "T1"), Flow("RAIL_L", "CMP1"), Flow("CMP1", "K1")]);

        var rendered = new LadderGridLayout().BuildNetwork(network);

        var c1 = Cell(rendered, "C1");
        var t1 = Cell(rendered, "T1");
        var cmp = Cell(rendered, "CMP1");
        var k1 = Cell(rendered, "K1");

        Assert.Equal("TimerOn", t1.Kind);
        Assert.Equal("Ton1", t1.Label);
        Assert.Equal("T#3s", t1.SubLabel);
        Assert.Equal(c1.X + 80, t1.X, 3);
        Assert.True(t1.X < Cell(rendered, "RAIL_R").X);

        // A compare conducts power like a contact, so it stays inside the series chain of its own rung.
        Assert.Equal("GT", cmp.SubLabel);
        Assert.Equal("Cnt1.CV GT 3", cmp.Label);
        Assert.Equal(cmp.X + 80, k1.X, 3);

        // Two rungs (timer rung and compare rung) → two rows, one wire per connection.
        Assert.Equal(2, rendered.RowCount);
        Assert.Equal(4, rendered.Wires.Count);
        AssertGeometryIsSane(rendered);
    }

    // ---- empty networks ---------------------------------------------------------------------------

    [Fact]
    public void EmptyNetwork_YieldsValidGeometryWithSynthesisedRails()
    {
        var layout = new LadderGridLayout();

        var railsOnly = layout.BuildNetwork(Network("N-rails", [PowerRailLeft.Create(), PowerRailRight.Create()]));
        Assert.Equal(2, railsOnly.Elements.Count);
        Assert.Empty(railsOnly.Wires);
        Assert.Equal(1, railsOnly.RowCount);
        Assert.Equal(2, railsOnly.ColumnCount);
        Assert.Equal(2 * 8 + 2 * 80d, railsOnly.Width, 3);
        Assert.Equal(2 * 8 + 1 * 40d, railsOnly.Height, 3);
        Assert.Equal("PowerRailLeft", railsOnly.Elements[0].Kind);
        Assert.Equal("PowerRailRight", railsOnly.Elements[1].Kind);
        AssertGeometryIsSane(railsOnly);

        // A network with no elements at all is still laid out (rails are part of the IR contract).
        var noElements = layout.BuildNetwork(Network("N-empty", []));
        Assert.Equal(2, noElements.Elements.Count);
        Assert.Empty(noElements.Wires);
        Assert.Equal(1, noElements.RowCount);
        Assert.Equal(2, noElements.ColumnCount);
        AssertGeometryIsSane(noElements);

        // A program with no networks at all keeps the program header.
        var program = LadderGridLayout.Layout(Program());
        Assert.Equal("P-LAYOUT", program.ProgramId);
        Assert.Empty(program.Networks);
    }

    // ---- determinism ------------------------------------------------------------------------------

    [Fact]
    public void Layout_IsDeterministicAcrossCallsAndInstances()
    {
        var program = Program(
            Network("N-mixed",
                [
                    PowerRailLeft.Create(),
                    new RungComment { Id = "CM1", Text = "Start/stop with seal-in" },
                    new RungComment { Id = "CM2", Text = "second note" },
                    new NormallyOpenContact { Id = "C1", Variable = "Start" },
                    new NormallyClosedContact { Id = "C2", Variable = "Stop" },
                    new NormallyOpenContact { Id = "C3", Variable = "Seal" },
                    new OutputCoil { Id = "K1", Variable = "Run" },
                    new TimerOn { Id = "T1", Preset = "T#2s", Instance = "Ton1" },
                    new Move { Id = "MV1", Source = "1", Target = "State" },
                    PowerRailRight.Create()
                ],
                [
                    Flow("RAIL_L", "C1"), Flow("C1", "C2"), Flow("C1", "C3"), Flow("C2", "K1"),
                    Flow("C3", "K1"), Flow("C2", "T1"), Flow("C2", "MV1")
                ],
                ["R1", "R2"],
                "seal-in rung"),
            Network("N-second",
                [PowerRailLeft.Create(), new OutputCoil { Id = "K2", Variable = "Lamp" }, PowerRailRight.Create()],
                [Flow("RAIL_L", "K2")]));

        var first = JsonSerializer.Serialize(LadderGridLayout.Layout(program));
        var second = JsonSerializer.Serialize(new LadderGridLayout(new LadderLayoutOptions()).Build(program));
        var engine = new LadderGridLayout();
        var third = JsonSerializer.Serialize(engine.Build(program));
        var fourth = JsonSerializer.Serialize(engine.Build(program));

        Assert.Equal(first, second);
        Assert.Equal(first, third);
        Assert.Equal(first, fourth);
        Assert.Contains("\"ProgramId\":\"P-LAYOUT\"", first);

        var rendered = LadderGridLayout.Layout(program).Networks[0];
        Assert.Equal("seal-in rung", rendered.Comment);
        Assert.Equal(["R1", "R2"], rendered.SourceRequirementIds);

        // The comment band sits above the rung; the rung itself occupies the rows below it.
        var comment = Cell(rendered, "CM1");
        Assert.Equal("Start/stop with seal-in", comment.Label);
        Assert.True(comment.Y < Cell(rendered, "C1").Y);
        Assert.True(Cell(rendered, "CM2").Y < Cell(rendered, "C1").Y);
        AssertGeometryIsSane(rendered);
    }

    // ---- wires ------------------------------------------------------------------------------------

    [Fact]
    public void Wires_AreOrthogonalAndAnchorOnElementEdges()
    {
        var network = Network("N-wire",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "A" },
                new NormallyOpenContact { Id = "C2", Variable = "B" },
                new NormallyOpenContact { Id = "C3", Variable = "C" },
                new OutputCoil { Id = "K1", Variable = "Out" },
                PowerRailRight.Create()
            ],
            [Flow("RAIL_L", "C1"), Flow("C1", "C2"), Flow("C1", "C3"), Flow("C2", "K1"), Flow("C3", "K1")]);

        var rendered = new LadderGridLayout().BuildNetwork(network);
        Assert.Equal(5, rendered.Wires.Count);

        foreach (var wire in rendered.Wires)
        {
            Assert.True(wire.Points.Count >= 2);
            foreach (var point in wire.Points)
            {
                Assert.InRange(point.X, 0d, rendered.Width);
                Assert.InRange(point.Y, 0d, rendered.Height);
            }
            for (var i = 1; i < wire.Points.Count; i++)
            {
                var dx = Math.Abs(wire.Points[i].X - wire.Points[i - 1].X);
                var dy = Math.Abs(wire.Points[i].Y - wire.Points[i - 1].Y);
                Assert.True(dx <= 0.001 || dy <= 0.001, "wire segments must be orthogonal");
            }
        }

        // The rail-to-contact wire leaves the left rail at the contact's row, so it stays straight.
        var c1 = Cell(rendered, "C1");
        var railWire = rendered.Wires[0];
        Assert.Equal(2, railWire.Points.Count);
        Assert.Equal(c1.Y + c1.Height / 2, railWire.Points[0].Y, 3);
        Assert.Equal(Cell(rendered, "RAIL_L").X + Cell(rendered, "RAIL_L").Width, railWire.Points[0].X, 3);
        Assert.Equal(c1.X, railWire.Points[1].X, 3);

        // A branch wire that drops to another row needs an elbow.
        Assert.Contains(rendered.Wires, w => w.Points.Count == 4);
        AssertGeometryIsSane(rendered);
    }

    // ---- options ----------------------------------------------------------------------------------

    [Fact]
    public void Options_ChangeTheGridButNeverTheLayoutInvariants()
    {
        var network = Network("N-options",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "A" },
                new NormallyOpenContact { Id = "C2", Variable = "B" },
                new OutputCoil { Id = "K1", Variable = "Out" },
                PowerRailRight.Create()
            ],
            [Flow("RAIL_L", "C1"), Flow("C1", "C2"), Flow("C2", "K1")]);

        var custom = new LadderGridLayout(new LadderLayoutOptions { CellWidth = 100, CellHeight = 50, MarginX = 20, MarginY = 10 })
            .BuildNetwork(network);
        var standard = new LadderGridLayout().BuildNetwork(network);

        Assert.Equal(2 * 20 + 5 * 100d, custom.Width, 3);
        Assert.Equal(2 * 10 + 1 * 50d, custom.Height, 3);
        Assert.Equal(Cell(custom, "C1").X + 100, Cell(custom, "C2").X, 3);
        Assert.NotEqual(Cell(standard, "C1").X, Cell(custom, "C1").X);
        AssertGeometryIsSane(custom);

        // Hiding the rails keeps every other element exactly where it was.
        var withoutRails = new LadderGridLayout(new LadderLayoutOptions { IncludeRails = false }).BuildNetwork(network);
        Assert.DoesNotContain(withoutRails.Elements, e => e.Kind is "PowerRailLeft" or "PowerRailRight");
        foreach (var id in new[] { "C1", "C2", "K1" })
        {
            Assert.Equal(Cell(standard, id).X, Cell(withoutRails, id).X, 3);
            Assert.Equal(Cell(standard, id).Y, Cell(withoutRails, id).Y, 3);
        }
        Assert.Equal(standard.ColumnCount, withoutRails.ColumnCount);
        AssertGeometryIsSane(withoutRails);
    }

    [Fact]
    public void Options_AreValidatedEagerly()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LadderGridLayout(new LadderLayoutOptions { CellWidth = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LadderGridLayout(new LadderLayoutOptions { CellHeight = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LadderGridLayout(new LadderLayoutOptions { ElementHeight = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LadderGridLayout(new LadderLayoutOptions { MarginX = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LadderGridLayout(new LadderLayoutOptions { MaxColumns = 0 }));
        Assert.Throws<ArgumentNullException>(() => new LadderGridLayout(null!));
    }
}
