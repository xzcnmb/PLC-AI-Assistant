using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using Xunit;

namespace PlcMcp.Engineering.Tests.Ladder;

/// <summary>Series-parallel reduction of rungs into boolean condition trees; the ST/SCL/mnemonic exporters rely on these results.</summary>
public class LadderConditionGraphTests
{
    private static LadderNetwork Network(List<LadderElement> extra, params (string From, string To)[] wires)
    {
        var elements = new List<LadderElement> { PowerRailLeft.Create() };
        elements.AddRange(extra);
        elements.Add(PowerRailRight.Create());
        var connections = wires.Select(w => new LadderConnection(w.From, LadderElement.OutPort, w.To, LadderElement.InPort)).ToList();
        return new LadderNetwork("N1", null, null, elements, connections, []);
    }

    private static LadderElement Contact(string id, bool nc = false)
        => nc ? new NormallyClosedContact { Id = id, Variable = id } : new NormallyOpenContact { Id = id, Variable = id };

    [Fact]
    public void SeriesContacts_ReduceToAnd()
    {
        var network = Network([Contact("Start"), Contact("Stop", nc: true), new OutputCoil { Id = "K1", Variable = "Run" }],
            (LadderNetwork.LeftRailId, "Start"), ("Start", "Stop"), ("Stop", "K1"));

        var r = LadderConditionGraph.Reduce(network, network.Elements.Single(e => e.Id == "K1"));

        Assert.Equal(ConditionReductionMethod.SeriesParallel, r.Method);
        Assert.Empty(r.Diagnostics);
        Assert.Equal("Start AND NOT Stop", LadderConditionText.ToText(r.Condition));
        var and = Assert.IsType<AndCondition>(r.Condition);
        Assert.Equal([new ContactCondition("Start", ContactForm.NormallyOpen), new ContactCondition("Stop", ContactForm.NormallyClosed)], and.Terms);
    }

    [Fact]
    public void ParallelBranches_ReduceToOr()
    {
        var network = Network([Contact("A"), Contact("B"), new OutputCoil { Id = "K1", Variable = "Run" }],
            (LadderNetwork.LeftRailId, "A"), (LadderNetwork.LeftRailId, "B"), ("A", "K1"), ("B", "K1"));

        var r = LadderConditionGraph.Reduce(network, network.Elements.Single(e => e.Id == "K1"));

        Assert.Equal(ConditionReductionMethod.SeriesParallel, r.Method);
        Assert.Equal("A OR B", LadderConditionText.ToText(r.Condition));
        Assert.Equal(["A", "B"], LadderConditionGraph.ReferencedVariables(r.Condition));
    }

    [Fact]
    public void SeriesParallel_NestedIsMinimal()
    {
        // (A OR B) AND C   — start/stop station with a common enable.
        var network = Network([Contact("A"), Contact("B"), Contact("C"), new OutputCoil { Id = "K1", Variable = "Run" }],
            (LadderNetwork.LeftRailId, "A"), (LadderNetwork.LeftRailId, "B"), ("A", "C"), ("B", "C"), ("C", "K1"));

        var r = LadderConditionGraph.Reduce(network, network.Elements.Single(e => e.Id == "K1"));

        Assert.Equal(ConditionReductionMethod.SeriesParallel, r.Method);
        Assert.Equal("(A OR B) AND C", LadderConditionText.ToText(r.Condition));
    }

    [Fact]
    public void Bridge_FallsBackToExactPathEnumeration()
    {
        // Wheatstone bridge: A and B in parallel, cross-link A→B. Not series-parallel.
        var network = Network([Contact("A"), Contact("B"), new OutputCoil { Id = "K1", Variable = "Run" }],
            (LadderNetwork.LeftRailId, "A"), (LadderNetwork.LeftRailId, "B"), ("A", "K1"), ("B", "K1"), ("A", "B"));

        var r = LadderConditionGraph.Reduce(network, network.Elements.Single(e => e.Id == "K1"));

        Assert.Equal(ConditionReductionMethod.PathEnumeration, r.Method);
        Assert.Empty(r.Diagnostics);
        Assert.Equal("A OR (A AND B) OR B", LadderConditionText.ToText(r.Condition));
    }

    [Fact]
    public void CompareAndEdgeContacts_AppearInTheTree()
    {
        var network = Network(
            [new PositiveEdgeContact { Id = "P", Variable = "Pulse" },
             new Compare { Id = "CMP", Operator = "GT", OperandA = "Cnt1.CV", OperandB = "3" },
             new TimerOn { Id = "T1", Preset = "T#3s", Instance = "Ton1" }],
            (LadderNetwork.LeftRailId, "P"), ("P", "CMP"), ("CMP", "T1"));

        var r = LadderConditionGraph.Reduce(network, network.Elements.Single(e => e.Id == "T1"));

        Assert.Equal("R_EDGE(Pulse) AND Cnt1.CV GT 3", LadderConditionText.ToText(r.Condition));
        Assert.Equal(["Pulse", "Cnt1.CV"], LadderConditionGraph.ReferencedVariables(r.Condition));
    }

    [Fact]
    public void UnfedTerminal_ReportsLdr210()
    {
        var network = Network([Contact("A"), new OutputCoil { Id = "K1", Variable = "Run" }], (LadderNetwork.LeftRailId, "A"));

        var r = LadderConditionGraph.Reduce(network, network.Elements.Single(e => e.Id == "K1"));

        Assert.Equal("LDR-210", Assert.Single(r.Diagnostics).Code);
        Assert.Equal(DiagnosticSeverity.Error, r.Diagnostics[0].Severity);
        Assert.Equal("K1", r.Diagnostics[0].ElementId);
        Assert.Equal(new ConstCondition(false), r.Condition);
    }

    [Fact]
    public void PathWithoutRail_ReportsLdr211()
    {
        var network = Network([Contact("A"), Contact("B"), new OutputCoil { Id = "K1", Variable = "Run" }],
            (LadderNetwork.LeftRailId, "A"), ("B", "K1"));

        var r = LadderConditionGraph.Reduce(network, network.Elements.Single(e => e.Id == "K1"));

        Assert.Equal("LDR-211", Assert.Single(r.Diagnostics).Code);
        Assert.Equal(new ConstCondition(false), r.Condition);
    }

    [Fact]
    public void ReduceAll_ReturnsEveryTerminalInElementOrder()
    {
        var network = Network([Contact("A"), new OutputCoil { Id = "K1", Variable = "Run" }, new SetCoil { Id = "K2", Variable = "L" }],
            (LadderNetwork.LeftRailId, "A"), ("A", "K1"), ("A", "K2"));

        var all = LadderConditionGraph.ReduceAll(network);

        Assert.Equal(["K1", "K2"], all.Select(x => x.Terminal.Id));
        Assert.All(all, x => Assert.Equal("A", LadderConditionText.ToText(x.Reduction.Condition)));
    }

    [Fact]
    public void ConnectionsToNonConductingElements_AreIgnored()
    {
        // A wire into the right rail or a coil from a coil must not leak into conditions.
        var network = Network([Contact("A"), new OutputCoil { Id = "K1", Variable = "Run" }, new SetCoil { Id = "K2", Variable = "L" }],
            (LadderNetwork.LeftRailId, "A"), ("A", "K1"), ("K1", "K2"), ("K1", LadderNetwork.RightRailId));

        var k1 = LadderConditionGraph.Reduce(network, network.Elements.Single(e => e.Id == "K1"));
        Assert.Equal("A", LadderConditionText.ToText(k1.Condition));

        var k2 = LadderConditionGraph.Reduce(network, network.Elements.Single(e => e.Id == "K2"));
        Assert.Contains(k2.Diagnostics, d => d.Code is "LDR-210" or "LDR-211");
    }

    [Fact]
    public void Simplify_AbsorbsConstants()
    {
        var a = new ContactCondition("A", ContactForm.NormallyOpen);

        Assert.Equal(a, LadderConditionSimplify.And(new ConstCondition(true), a));
        Assert.Equal(a, LadderConditionSimplify.And(a, new ConstCondition(true)));
        Assert.Equal(new ConstCondition(false), LadderConditionSimplify.And(new ConstCondition(false), a));
        Assert.Equal(new ConstCondition(true), LadderConditionSimplify.Or([a, new ConstCondition(true)]));
        Assert.Equal(new ConstCondition(false), LadderConditionSimplify.Or([]));
        Assert.Equal(a, LadderConditionSimplify.Or([a, new ConstCondition(false)]));

        var nested = LadderConditionSimplify.And(LadderConditionSimplify.And(a, a), a);
        var and = Assert.IsType<AndCondition>(nested);
        Assert.Equal(3, and.Terms.Count);
    }

    [Fact]
    public void ToText_FormatsEveryForm()
    {
        Assert.Equal("TRUE", LadderConditionText.ToText(new ConstCondition(true)));
        Assert.Equal("NOT X", LadderConditionText.ToText(new ContactCondition("X", ContactForm.NormallyClosed)));
        Assert.Equal("R_EDGE(X)", LadderConditionText.ToText(new ContactCondition("X", ContactForm.RisingEdge)));
        Assert.Equal("F_EDGE(X)", LadderConditionText.ToText(new ContactCondition("X", ContactForm.FallingEdge)));
        Assert.Equal("N >= 5", LadderConditionText.ToText(new CompareCondition(">=", "N", "5")));
        Assert.Equal("NOT (X OR Y)", LadderConditionText.ToText(new NotCondition(new OrCondition([new ContactCondition("X", ContactForm.NormallyOpen), new ContactCondition("Y", ContactForm.NormallyOpen)]))));
        Assert.Equal("(X AND Y) OR Z", LadderConditionText.ToText(new OrCondition(
            [new AndCondition([new ContactCondition("X", ContactForm.NormallyOpen), new ContactCondition("Y", ContactForm.NormallyOpen)]), new ContactCondition("Z", ContactForm.NormallyOpen)])));
    }

    [Fact]
    public void IsIdentifier_RejectsLiterals()
    {
        Assert.True(LadderConditionGraph.IsIdentifier("Cnt1.CV"));
        Assert.True(LadderConditionGraph.IsIdentifier("_x"));
        Assert.False(LadderConditionGraph.IsIdentifier("3"));
        Assert.False(LadderConditionGraph.IsIdentifier("'abc'"));
        Assert.False(LadderConditionGraph.IsIdentifier("T#1s"));
        Assert.False(LadderConditionGraph.IsIdentifier(" "));
    }
}
