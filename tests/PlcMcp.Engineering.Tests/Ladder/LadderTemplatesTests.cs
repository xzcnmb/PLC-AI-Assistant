using System.Text.Json;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Builder;
using Xunit;

namespace PlcMcp.Engineering.Tests.Ladder;

/// <summary>
/// <see cref="LadderTemplates"/>: each template must be a complete, invariant-clean program whose rungs reduce to the
/// documented boolean condition (start/stop latch, delay-on timer, count-to-batch pulse).
/// </summary>
public class LadderTemplatesTests
{
    public static TheoryData<string> TemplateIds() => new()
    {
        LadderTemplates.StartStopLatchProgramId,
        LadderTemplates.TimerDelayOnProgramId,
        LadderTemplates.CounterBatchProgramId
    };

    private static void AssertInvariants(LadderProgram program)
    {
        var diagnostics = LadderIrInvariants.Validate(program);
        Assert.True(diagnostics.Count == 0,
            "IR invariant violations:" + Environment.NewLine +
            string.Join(Environment.NewLine, diagnostics.Select(d => $"{d.Code} ({d.NetworkId}/{d.ElementId}): {d.Message}")));
    }

    private static IReadOnlyList<(LadderElement Terminal, LadderConditionReduction Reduction)> ReduceNetwork(LadderProgram program, int index)
        => LadderConditionGraph.ReduceAll(program.Networks[index]);

    private static string Text(LadderCondition condition) => LadderConditionText.ToText(condition);

    // ---- start/stop latch ------------------------------------------------------------------------

    [Fact]
    public void StartStopLatch_ReducesToSealInCondition()
    {
        var program = LadderTemplates.StartStopLatch();

        AssertInvariants(program);
        Assert.Equal(LadderTemplates.StartStopLatchProgramId, program.ProgramId);
        Assert.Equal("Start/stop latch (seal-in)", program.Title);

        var network = Assert.Single(program.Networks);
        Assert.Equal(["RAIL_L", "S1", "S3", "S2", "K1", "RAIL_R"], network.Elements.Select(e => e.Id));
        Assert.Equal(5, network.Connections.Count);
        Assert.IsType<NormallyClosedContact>(network.Elements.Single(e => e.Id == "S2"));

        var reduction = Assert.Single(LadderConditionGraph.ReduceAll(network));
        Assert.Equal("K1", reduction.Terminal.Id);
        Assert.Empty(reduction.Reduction.Diagnostics);

        var text = Text(reduction.Reduction.Condition);
        Assert.Equal("(Start OR Run) AND NOT Stop", text);
        Assert.Contains("Start", text);
        Assert.Contains("NOT Stop", text);
        Assert.Equal(["Start", "Run", "Stop"], LadderConditionGraph.ReferencedVariables(reduction.Reduction.Condition));
    }

    [Fact]
    public void StartStopLatch_HonoursCustomVariableNames()
    {
        var program = LadderTemplates.StartStopLatch("MY_PROG", "SB_Start", "SB_Stop", "Motor", "custom");

        AssertInvariants(program);
        Assert.Equal("MY_PROG", program.ProgramId);
        Assert.Equal("custom", program.Title);
        Assert.Equal("(SB_Start OR Motor) AND NOT SB_Stop",
            Text(Assert.Single(ReduceNetwork(program, 0)).Reduction.Condition));
    }

    // ---- delay-on timer --------------------------------------------------------------------------

    [Fact]
    public void TimerDelayOn_StartsTheTimerAndReadsItsDoneBitInTheNextRung()
    {
        var program = LadderTemplates.TimerDelayOn();

        AssertInvariants(program);
        Assert.Equal(LadderTemplates.TimerDelayOnProgramId, program.ProgramId);
        Assert.Equal(2, program.Networks.Count);

        var timer = Assert.IsType<TimerOn>(program.Networks[0].Elements.Single(e => e is TimerOn));
        Assert.Equal("T1", timer.Id);
        Assert.Equal("Ton1", timer.Instance);
        Assert.Equal("T#3s", timer.Preset);
        Assert.DoesNotContain(program.Networks[0].Connections, c => c.FromElementId == timer.Id);

        Assert.Equal("Enable", Text(Assert.Single(ReduceNetwork(program, 0)).Reduction.Condition));
        Assert.Equal("Ton1.Q", Text(Assert.Single(ReduceNetwork(program, 1)).Reduction.Condition));
        Assert.Contains(program.Networks[1].Elements, e => e is NormallyOpenContact { Variable: "Ton1.Q" });
    }

    [Fact]
    public void TimerDelayOn_HonoursCustomTimerInstanceAndPreset()
    {
        var program = LadderTemplates.TimerDelayOn(preset: "T#1m30s", timerInstance: "DelayDone");

        AssertInvariants(program);
        var timer = Assert.IsType<TimerOn>(program.Networks[0].Elements.Single(e => e is TimerOn));
        Assert.Equal("DelayDone", timer.Instance);
        Assert.Equal("T#1m30s", timer.Preset);
        Assert.Equal("DelayDone.Q", Text(Assert.Single(ReduceNetwork(program, 1)).Reduction.Condition));
    }

    // ---- count-to-batch pulse --------------------------------------------------------------------

    [Fact]
    public void CounterBatch_CountsEdgesAndPulsesTheBatchOutput()
    {
        var program = LadderTemplates.CounterBatch();

        AssertInvariants(program);
        Assert.Equal(LadderTemplates.CounterBatchProgramId, program.ProgramId);
        Assert.Equal(2, program.Networks.Count);

        var counter = Assert.IsType<CounterUp>(program.Networks[0].Elements.Single(e => e is CounterUp));
        Assert.Equal("Cnt1", counter.Instance);
        Assert.Equal("10", counter.Preset);
        Assert.Equal("ResetBatch", counter.Reset);
        Assert.DoesNotContain(program.Networks[0].Connections, c => c.FromElementId == counter.Id);
        Assert.Contains(program.Networks[0].Elements, e => e is PositiveEdgeContact { Variable: "PartSensor" });

        Assert.Equal("R_EDGE(PartSensor)", Text(Assert.Single(ReduceNetwork(program, 0)).Reduction.Condition));

        var batchRung = ReduceNetwork(program, 1);
        Assert.Equal(["K1", "K2"], batchRung.Select(r => r.Terminal.Id));
        Assert.All(batchRung, r => Assert.Equal("Cnt1.Q", Text(r.Reduction.Condition)));
    }

    [Fact]
    public void CounterBatch_HonoursCustomPresetAndCounterInstance()
    {
        var program = LadderTemplates.CounterBatch(preset: "250", counterInstance: "BoxCount", resetVariable: "ClearBox");

        AssertInvariants(program);
        var counter = Assert.IsType<CounterUp>(program.Networks[0].Elements.Single(e => e is CounterUp));
        Assert.Equal("BoxCount", counter.Instance);
        Assert.Equal("250", counter.Preset);
        Assert.Equal("ClearBox", counter.Reset);
        Assert.All(ReduceNetwork(program, 1), r => Assert.Equal("BoxCount.Q", Text(r.Reduction.Condition)));
    }

    // ---- every template ---------------------------------------------------------------------------

    [Fact]
    public void AllTemplates_AreInvariantCleanAndRoundTripThroughJson()
    {
        var programs = LadderTemplates.All();

        Assert.Equal(3, programs.Count);
        Assert.Equal(
            [LadderTemplates.StartStopLatchProgramId, LadderTemplates.TimerDelayOnProgramId, LadderTemplates.CounterBatchProgramId],
            programs.Select(p => p.ProgramId));

        foreach (var program in programs)
        {
            AssertInvariants(program);
            Assert.Equal(LadderIrSchema.Version, program.SchemaVersion);
            Assert.False(string.IsNullOrWhiteSpace(program.Title));

            foreach (var network in program.Networks)
            {
                Assert.Single(network.Elements.OfType<PowerRailLeft>());
                Assert.Single(network.Elements.OfType<PowerRailRight>());
                Assert.DoesNotContain(network.Connections, c => c.FromPort != LadderElement.OutPort || c.ToPort != LadderElement.InPort);
            }

            // Every terminal reduces without diagnostics: the templates are always wired from the left rail.
            foreach (var network in program.Networks)
                Assert.All(LadderConditionGraph.ReduceAll(network), r => Assert.Empty(r.Reduction.Diagnostics));

            var json = JsonSerializer.Serialize(program, LadderIrSchema.JsonOptions);
            var back = JsonSerializer.Deserialize<LadderProgram>(json, LadderIrSchema.JsonOptions);
            Assert.NotNull(back);
            Assert.Equal(json, JsonSerializer.Serialize(back!, LadderIrSchema.JsonOptions));
            AssertInvariants(back!);
        }
    }

    [Theory]
    [MemberData(nameof(TemplateIds))]
    public void EveryTemplateCanBeIdentifiedByItsProgramId(string programId)
    {
        var program = LadderTemplates.All().Single(p => p.ProgramId == programId);

        Assert.NotEmpty(program.Networks);
        Assert.All(program.Networks, n => Assert.False(string.IsNullOrWhiteSpace(n.Id)));
    }
}
