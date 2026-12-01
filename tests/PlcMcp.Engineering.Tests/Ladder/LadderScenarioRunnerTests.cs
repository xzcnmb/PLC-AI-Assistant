using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Scenarios;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Tests.Ladder;

/// <summary>
/// Contract tests for <see cref="LadderScenarioRunner"/>: a scenario is a step sequence (set inputs → run N scans → assert variable values)
/// replayed against <see cref="ILadderSimulator"/>. The level-1 engine (W04) is not merged, so these tests use <see cref="StubLadderSimulator"/>.
/// </summary>
public class LadderScenarioRunnerTests
{
    /// <summary>Variable table used to resolve data types: <c>Ticks</c> is INT so an expected "3" is an integer, not BOOL TRUE.</summary>
    private static EngineeringProject Project() => new()
    {
        ProjectId = "PRJ-W05",
        Title = "Scenario runner fixture",
        Variables =
        [
            new VariableDefinition { Name = "Start", DataType = "BOOL", Kind = VariableKind.Input },
            new VariableDefinition { Name = "Stop", DataType = "BOOL", Kind = VariableKind.Input },
            new VariableDefinition { Name = "Run", DataType = "BOOL", Kind = VariableKind.Output },
            new VariableDefinition { Name = "Ticks", DataType = "INT", Kind = VariableKind.Internal }
        ]
    };

    /// <summary>RUN mirrors START once per scan; every scan writes the scan index into TICKS.</summary>
    private static StubLadderSimulator Simulator() => new(
        new Dictionary<string, LadderValue>
        {
            ["Start"] = LadderValue.Of(false),
            ["Stop"] = LadderValue.Of(false),
            ["Run"] = LadderValue.Of(false),
            ["Ticks"] = LadderValue.Of(0L)
        },
        inputs: ["Start", "Stop"],
        mirror: new Dictionary<string, string> { ["Run"] = "Start" },
        scanCounterVariable: "Ticks");

    [Fact]
    public void AllStepsPass_CollectsActualValuesAndScanCounts()
    {
        var runner = new LadderScenarioRunner(Simulator(), Project());
        var scenario = new VerificationScenario
        {
            Id = "SC-1",
            Title = "Start holds run",
            SourceRequirementIds = ["R1"],
            InitialInputs = new Dictionary<string, string> { ["Start"] = "false" },
            Steps =
            [
                new ScenarioStep
                {
                    Comment = "press start, one scan",
                    SetInputs = new Dictionary<string, string> { ["Start"] = "true" },
                    SettleScans = 1,
                    Assertions =
                    [
                        new ScenarioAssertion { Variable = "Run", Operator = AssertionOperator.IsTrue, SourceRequirementIds = ["R1"] },
                        new ScenarioAssertion { Variable = "Ticks", Operator = AssertionOperator.GreaterThan, Expected = "0" }
                    ]
                },
                new ScenarioStep
                {
                    Comment = "release start, two scans",
                    SetInputs = new Dictionary<string, string> { ["Start"] = "false" },
                    SettleScans = 2,
                    Assertions =
                    [
                        new ScenarioAssertion { Variable = "Run", Operator = AssertionOperator.IsFalse },
                        new ScenarioAssertion { Variable = "Ticks", Operator = AssertionOperator.Equals, Expected = "3" }
                    ]
                }
            ]
        };

        var result = runner.Run(scenario);

        Assert.True(result.Passed);
        Assert.Equal("SC-1", result.ScenarioId);
        Assert.Equal(2, result.Steps.Count);
        Assert.All(result.Steps, step => Assert.True(step.Passed));
        Assert.Empty(result.FailedSteps);
        Assert.Empty(result.FailedAssertions);
        Assert.Equal(3, result.TotalScans); // 1 + 2 scans, simulator state carried across steps
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        Assert.Equal(new[] { "Start=true" }, result.Steps[0].AppliedInputs);
        Assert.Equal(1, result.Steps[0].ScansExecuted);
        Assert.Equal("true", result.Steps[0].Assertions[0].Actual);
        Assert.Equal("false", result.Steps[1].Assertions[0].Actual);
        Assert.Equal("3", result.Steps[1].Assertions[1].Actual);
        Assert.Equal(new[] { "R1" }, result.Steps[0].Assertions[0].SourceRequirementIds);
    }

    [Fact]
    public void FailedAssertion_ReportsExpectedAndActualAndKeepsRunning()
    {
        var runner = new LadderScenarioRunner(Simulator(), Project());
        var scenario = new VerificationScenario
        {
            Id = "SC-2",
            Title = "Wrong expectation",
            Steps =
            [
                new ScenarioStep
                {
                    Comment = "start is off, but the assertion claims RUN is on",
                    SetInputs = new Dictionary<string, string> { ["Start"] = "false" },
                    Assertions = [new ScenarioAssertion { Variable = "Run", Operator = AssertionOperator.IsTrue }]
                },
                new ScenarioStep
                {
                    Comment = "same state, correct assertion",
                    Assertions = [new ScenarioAssertion { Variable = "Run", Operator = AssertionOperator.IsFalse }]
                }
            ]
        };

        var result = runner.Run(scenario);

        Assert.False(result.Passed);
        Assert.Equal(2, result.Steps.Count); // a failed step does not stop the scenario
        Assert.False(result.Steps[0].Passed);
        Assert.True(result.Steps[1].Passed);

        var failed = Assert.Single(result.FailedAssertions);
        Assert.Equal("Run", failed.Variable);
        Assert.Equal(AssertionOperator.IsTrue, failed.Operator);
        Assert.False(failed.Passed);
        Assert.Equal("false", failed.Actual);
        Assert.Contains(result.Diagnostics, d => d.Code == "SCN-004" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void UnknownVariableInSetInputs_ReportsErrorAndDoesNotWrite()
    {
        var runner = new LadderScenarioRunner(Simulator(), Project());
        var scenario = new VerificationScenario
        {
            Id = "SC-3",
            Title = "Unknown input",
            Steps =
            [
                new ScenarioStep
                {
                    SetInputs = new Dictionary<string, string> { ["Ghost"] = "true" },
                    Assertions = [new ScenarioAssertion { Variable = "Run", Operator = AssertionOperator.IsFalse }]
                }
            ]
        };

        var result = runner.Run(scenario);

        Assert.False(result.Passed);
        var step = Assert.Single(result.Steps);
        Assert.False(step.Passed);
        Assert.Empty(step.AppliedInputs);
        var error = Assert.Single(step.Diagnostics);
        Assert.Equal("SCN-001", error.Code);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains("Ghost", error.Message);
        Assert.Contains(result.Diagnostics, d => d.Code == "SCN-001");
    }

    [Fact]
    public void UnknownVariableInAssertion_ReportsErrorWithNoActualValue()
    {
        var runner = new LadderScenarioRunner(Simulator(), Project());
        var scenario = new VerificationScenario
        {
            Id = "SC-4",
            Title = "Unknown assertion variable",
            Steps =
            [
                new ScenarioStep
                {
                    Assertions = [new ScenarioAssertion { Variable = "Ghost", Operator = AssertionOperator.Equals, Expected = "1" }]
                }
            ]
        };

        var result = runner.Run(scenario);

        Assert.False(result.Passed);
        var step = Assert.Single(result.Steps);
        var assertion = Assert.Single(step.Assertions);
        Assert.False(assertion.Passed);
        Assert.Null(assertion.Actual);
        Assert.Equal("SCN-001", Assert.Single(step.Diagnostics).Code);
        Assert.Contains("Ghost", assertion.Message!);
    }

    [Fact]
    public void ChangedAndUnchanged_CompareAgainstTheValueHeldWhenTheStepStarted()
    {
        var runner = new LadderScenarioRunner(Simulator(), Project());
        var scenario = new VerificationScenario
        {
            Id = "SC-5",
            Title = "Change detection",
            Steps =
            [
                new ScenarioStep
                {
                    SetInputs = new Dictionary<string, string> { ["Start"] = "true" },
                    Assertions =
                    [
                        new ScenarioAssertion { Variable = "Run", Operator = AssertionOperator.Changed },
                        new ScenarioAssertion { Variable = "Stop", Operator = AssertionOperator.Unchanged }
                    ]
                },
                new ScenarioStep
                {
                    SetInputs = new Dictionary<string, string> { ["Start"] = "true" },
                    SettleScans = 2,
                    Assertions =
                    [
                        new ScenarioAssertion { Variable = "Run", Operator = AssertionOperator.Unchanged },
                        new ScenarioAssertion { Variable = "Ticks", Operator = AssertionOperator.Changed }
                    ]
                }
            ]
        };

        var result = runner.Run(scenario);

        Assert.True(result.Passed);
        Assert.Equal("true", result.Steps[0].Assertions[0].Actual);
        Assert.Equal("3", result.Steps[1].Assertions[1].Actual);
        Assert.Empty(result.FailedAssertions);
    }

    [Fact]
    public void ReadOnlyVariable_IsRejectedAsInput()
    {
        var runner = new LadderScenarioRunner(Simulator(), Project());
        var scenario = new VerificationScenario
        {
            Id = "SC-6",
            Title = "Read-only write",
            // Run is driven by an element, so the simulator must refuse the write.
            Steps = [new ScenarioStep { SetInputs = new Dictionary<string, string> { ["Run"] = "true" } }]
        };

        var result = runner.Run(scenario);

        Assert.False(result.Passed);
        var step = Assert.Single(result.Steps);
        Assert.False(step.Passed);
        var diagnostic = Assert.Single(step.Diagnostics);
        Assert.Equal("SCN-003", diagnostic.Code);
        Assert.Contains("Run", diagnostic.Message);
    }

    [Fact]
    public void RunAll_ResetsTheSimulatorBetweenScenarios()
    {
        var simulator = Simulator();
        var runner = new LadderScenarioRunner(simulator, Project());

        var first = new VerificationScenario
        {
            Id = "A",
            Title = "Ticks reaches 2",
            Steps = [new ScenarioStep { SettleScans = 2, Assertions = [new ScenarioAssertion { Variable = "Ticks", Operator = AssertionOperator.Equals, Expected = "2" }] }]
        };
        var second = new VerificationScenario
        {
            Id = "B",
            Title = "Ticks restarts at 1",
            Steps = [new ScenarioStep { SettleScans = 1, Assertions = [new ScenarioAssertion { Variable = "Ticks", Operator = AssertionOperator.Equals, Expected = "1" }] }]
        };

        var results = runner.RunAll([first, second]);

        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.True(r.Passed));
        Assert.Equal(new[] { "A", "B" }, results.Select(r => r.ScenarioId));
    }
}
