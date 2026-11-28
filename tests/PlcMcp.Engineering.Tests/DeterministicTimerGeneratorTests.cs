using System.Globalization;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Testing.Scenarios;
using PlcMcp.Engineering.Testing.Simulation;

namespace PlcMcp.Engineering.Tests;

public sealed class DeterministicTimerGeneratorTests
{
    [Fact]
    public void Ton_has_one_boolean_writer_and_exact_preset_with_false_reset()
    {
        EngineeringProject project = Project();
        var result = DeterministicLogicGenerator.GenerateLadder(project, Request());
        Assert.True(result.Success, EngineeringJson.Serialize(result.Diagnostics));
        var timer = Assert.Single(result.Program!.Networks.SelectMany(n => n.Nodes), n => n.Kind == LadderElementKind.TimerOn);
        Assert.Equal("Done", timer.Variable);
        Assert.Equal("20", Assert.Single(timer.Parameters).Value);
        Assert.Equal(new[] { "IN", "Q" }, timer.Ports.Select(p => p.Id));
        Assert.Single(result.Program.Networks.SelectMany(n => n.Nodes), n => n.Variable == "Done");
        Assert.True(LadderValidator.Validate(result.Program, project.Variables).Passed);

        var simulation = LadderSimulator.Run(result.Program, new VerificationScenario
        {
            ScenarioId = "ton-boundary-reset", CycleMs = 10, DurationMs = 80,
            Steps = new[] { Step(10, true), Step(40, false), Step(50, true) },
            Assertions = new[]
            {
                Check(20, false), Check(30, true), Check(40, false), Check(60, false), Check(70, true)
            }
        }, project.Variables);
        Assert.True(simulation.Passed, EngineeringJson.Serialize(simulation));
    }

    [Fact]
    public void St_declares_nonretained_ton_instance_and_calls_it_on_every_scan()
    {
        var result = DeterministicLogicGenerator.GenerateStructuredText(Project(), Request());
        Assert.True(result.Success, EngineeringJson.Serialize(result.Diagnostics));
        Assert.Contains("    StartTimer : TON;\n", result.Source);
        Assert.Contains("StartTimer(IN := Enable, PT := T#20ms);\nDone := StartTimer.Q;\n", result.Source);
        Assert.DoesNotContain("IF Enable", result.Source);
        Assert.DoesNotContain("VAR RETAIN", result.Source);
    }

    [Fact]
    public void Timer_and_boolean_rungs_share_id_order_and_are_culture_independent()
    {
        var request = Request() with
        {
            Rungs = new[] { new LogicRungSpecification("z", "Consumer", "Done", "Run", LadderElementKind.OutputCoil, new[] { "R1" }) }
        };
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            var first = DeterministicLogicGenerator.GenerateLadder(Project(), request);
            var st = DeterministicLogicGenerator.GenerateStructuredText(Project(), request);
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var second = DeterministicLogicGenerator.GenerateLadder(Project(), request);
            Assert.True(first.Success, EngineeringJson.Serialize(first.Diagnostics));
            Assert.Equal(new[] { "Timer", "Consumer" }, first.Program!.Networks.Select(n => n.Title));
            Assert.Equal(EngineeringJson.Serialize(first.Program), EngineeringJson.Serialize(second.Program));
            Assert.True(st.Source!.IndexOf("StartTimer(IN", StringComparison.Ordinal) < st.Source.IndexOf("Run := Done", StringComparison.Ordinal));
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void Invalid_or_unbounded_preset_is_rejected_by_both_generators(int preset)
        => AssertRejected(Request() with { Timers = new[] { Timer() with { PresetMs = preset } } }, "GEN_TIMER_PRESET");

    [Theory]
    [InlineData("Done")]
    [InlineData("enable")]
    [InlineData("MAIN")]
    [InlineData("TON")]
    [InlineData("bad();")]
    public void Timer_instance_cannot_alias_a_variable_program_type_or_invalid_identifier(string instance)
        => AssertRejected(Request() with { Timers = new[] { Timer() with { TimerInstance = instance } } }, "GEN_TIMER_INSTANCE");

    [Fact]
    public void Duplicate_timer_instance_rung_id_and_writer_are_rejected()
    {
        AssertRejected(Request() with { Timers = new[] { Timer(), Timer() with { Id = "b", TimerInstance = "starttimer", OutputVariable = "Run" } } }, "GEN_TIMER_INSTANCE");
        AssertRejected(Request() with { Rungs = new[] { new LogicRungSpecification("a", "Duplicate", "Enable", "Run", LadderElementKind.OutputCoil, new[] { "R1" }) } }, "GEN_RUNG_DUPLICATE");
        AssertRejected(Request() with { Rungs = new[] { new LogicRungSpecification("b", "Duplicate writer", "Enable", "Done", LadderElementKind.OutputCoil, new[] { "R1" }) } }, "GEN_MULTIPLE_WRITERS");
    }

    [Fact]
    public void Null_timer_shape_and_unknown_trace_are_rejected()
    {
        AssertRejected(Request() with { Timers = null! }, "GEN_TIMER_SHAPE");
        AssertRejected(Request() with { Timers = new LogicTimerOnSpecification[] { null! } }, "GEN_TIMER_NULL");
        AssertRejected(Request() with { Timers = new[] { Timer() with { SourceRequirementIds = new[] { "unknown" } } } }, "GEN_TRACE_UNKNOWN");
    }

    [Fact]
    public void Network_budget_cannot_be_bypassed_with_separate_timer_collection()
    {
        var rungs = Enumerable.Range(0, 100).Select(i => new LogicRungSpecification($"r{i}", "Logic", "Enable", "Run", LadderElementKind.OutputCoil, new[] { "R1" })).ToArray();
        AssertRejected(Request() with { Rungs = rungs }, "GEN_NETWORK_BUDGET");
    }

    private static void AssertRejected(DeterministicGenerationRequest request, string code)
    {
        var ladder = DeterministicLogicGenerator.GenerateLadder(Project(), request);
        var st = DeterministicLogicGenerator.GenerateStructuredText(Project(), request);
        Assert.False(ladder.Success);
        Assert.Null(ladder.Program);
        Assert.False(st.Success);
        Assert.Null(st.Source);
        Assert.Contains(ladder.Diagnostics, d => d.Code == code);
        Assert.Contains(st.Diagnostics, d => d.Code == code);
    }

    private static LogicTimerOnSpecification Timer() => new("a", "Timer", "Enable", "StartTimer", "Done", 20, new[] { "R1" });
    private static DeterministicGenerationRequest Request() => new("MAIN", Array.Empty<LogicRungSpecification>()) { Timers = new[] { Timer() } };
    private static ScenarioStep Step(int time, bool enabled) => new() { AtMs = time, SetInputs = new Dictionary<string, bool> { ["Enable"] = enabled } };
    private static ScenarioAssertion Check(int time, bool value) => new() { AtMs = time, Variable = "Done", Expected = value };
    private static EngineeringProject Project() => new()
    {
        ProjectId = "timer-project", Name = "Timer project",
        Requirements = new[] { new EngineeringRequirement { Id = "R1", Title = "Delay", SourceText = "Wait", Description = "Wait", ExpectedBehavior = "Delayed Q" } },
        Variables = new[]
        {
            new EngineeringVariable { Symbol = "Enable", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "Done", DataType = PlcDataType.Bool },
            new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output }
        }
    };
}
