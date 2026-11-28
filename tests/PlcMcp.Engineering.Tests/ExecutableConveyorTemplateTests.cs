using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Planning;
using PlcMcp.Engineering.Testing.Scenarios;
using PlcMcp.Engineering.Testing.Simulation;
using Xunit;

namespace PlcMcp.Engineering.Tests;

public sealed class ExecutableConveyorTemplateTests
{
    [Fact]
    public void Generate_DefaultRetainsThePlanningOnlyTemplate()
    {
        var result = new ConveyorMotorTemplate().Generate(new(new ConveyorMotorTemplateOptions()));
        Assert.False(result.HasErrors);
        Assert.Equal("SafeStopRequireManualRestart", result.StateMachine!.PowerLossPolicy);
        Assert.Contains(result.StateMachine.States.SelectMany(state => state.EntryActions), action => action.StartsWith("StartTimeoutTimer(", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Variables, variable => variable.Symbol.EndsWith("_AutoRunActive", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("resume", "PLAN_EXECUTABLE_POWER_LOSS_POLICY")]
    [InlineData("Cold_Start_Idle", "PLAN_EXECUTABLE_POWER_LOSS_POLICY")]
    [InlineData("jam", "PLAN_EXECUTABLE_FEATURE_UNSUPPORTED")]
    [InlineData("stop-timer", "PLAN_EXECUTABLE_FEATURE_UNSUPPORTED")]
    [InlineData("automatic-reset", "PLAN_EXECUTABLE_RESET_REQUIRED")]
    [InlineData("custom-mode", "PLAN_EXECUTABLE_MODE_POLICY_UNSUPPORTED")]
    public void Generate_RejectsUnimplementedPoliciesBeforeProducingAController(string feature, string code)
    {
        var options = Options();
        options = feature switch
        {
            "resume" => options with { PowerLossPolicy = "Resume previous state" },
            "Cold_Start_Idle" => options with { PowerLossPolicy = "Cold_Start_Idle" },
            "jam" => options with { IncludeJamSensor = true },
            "stop-timer" => options with { StopFeedbackTimeoutMs = 100 },
            "automatic-reset" => options with { RequireManualResetOnFault = false },
            _ => options with { ManualAutoConstraint = "Infer my custom policy" }
        };
        var result = new ConveyorMotorTemplate().Generate(new(options));
        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == code && diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Null(result.StateMachine);
        Assert.Empty(result.Variables);
    }

    [Fact]
    public void Generate_ExecutableOutputHasNoInventedAddressesOrUncomputedControlSignals()
    {
        var result = new ConveyorMotorTemplate().Generate(new(Options(), Requirements()));
        Assert.False(result.HasErrors);
        Assert.All(result.Variables, variable => Assert.Null(variable.Address));
        Assert.DoesNotContain(result.Variables, variable => variable.Symbol.EndsWith("_InterlockPermissive", StringComparison.Ordinal)
            || variable.Symbol.EndsWith("_CurrentState", StringComparison.Ordinal));
        Assert.All(result.Alarms, alarm => Assert.Contains(result.Variables, variable => variable.Symbol == alarm.Trigger));
        Assert.Null(result.StateMachine!.ManualAutoConstraint);
        Assert.All(result.StateMachine.Transitions, transition => Assert.Null(transition.FailureBehavior));
    }

    [Fact]
    public void Simulate_OverloadReasonIsLatchedIndependentlyAndEveryResetPrerequisiteIsRequired()
    {
        var controller = Lower();
        Run(controller,
        [
            Step(10, ("StartButton", true)), Step(20, ("RunFeedback", true), ("StartButton", false)),
            Step(30, ("OverloadTripped", true)), Step(40, ("OverloadTripped", false), ("FaultReset", true)),
            Step(50, ("RunFeedback", false), ("StartButton", true)), Step(60, ("StartButton", false), ("ManualJogCommand", true)),
            Step(70, ("ManualJogCommand", false), ("ManualMode", true)), Step(80, ("ManualMode", false))
        ],
        [
            Is(30, "RunCommand", false), Is(30, "OverloadFault", true), Is(30, "StartTimeoutFault", false),
            Is(40, "FaultLatched", true), Is(50, "FaultLatched", true), Is(60, "FaultLatched", true), Is(70, "FaultLatched", true),
            Is(80, "FaultLatched", false), Is(80, "OverloadFault", false), Is(80, "FaultIndicator", false), Is(80, "RunCommand", false)
        ]);
    }

    [Fact]
    public void Simulate_TimeoutReasonIsSeparateAndStartsAtTheRunCommandScan()
    {
        var controller = Lower(Options() with { StartFeedbackTimeoutMs = 20 });
        Run(controller,
        [Step(10, ("StartButton", true)), Step(20, ("StartButton", false)), Step(40, ("FaultReset", true))],
        [
            Is(10, "RunCommand", true), Is(20, "FaultLatched", false),
            Is(30, "RunCommand", false), Is(30, "FaultLatched", true), Is(30, "StartTimeoutFault", true), Is(30, "OverloadFault", false),
            Is(40, "StartTimeoutFault", false), Is(40, "FaultLatched", false)
        ]);
    }

    [Fact]
    public void Simulate_ChangingFromAutoToManualFirstWithdrawsTheRunCommand()
    {
        var controller = Lower();
        Run(controller,
        [
            Step(10, ("StartButton", true)), Step(20, ("RunFeedback", true), ("StartButton", false)),
            Step(30, ("AutoMode", false), ("ManualMode", true), ("ManualJogCommand", true))
        ],
        [Is(20, "RunCommand", true), Is(30, "RunCommand", false), Is(40, "RunCommand", false), Is(40, "FaultLatched", false)]);
    }

    [Fact]
    public void Simulate_ManualJogReleaseAndFeedbackDropAreANormalStop()
    {
        var controller = Lower();
        Run(controller,
        [
            Step(10, ("AutoMode", false), ("ManualMode", true), ("ManualJogCommand", true)),
            Step(20, ("RunFeedback", true)), Step(30, ("ManualJogCommand", false), ("RunFeedback", false))
        ],
        [Is(20, "RunCommand", true), Is(30, "RunCommand", false), Is(30, "FaultLatched", false), Is(40, "FaultLatched", false)]);
    }

    [Fact]
    public void Simulate_StopPreemptsAnExpiringStartupTimer()
    {
        var controller = Lower(Options() with { StartFeedbackTimeoutMs = 20 });
        Run(controller,
        [Step(10, ("StartButton", true)), Step(20, ("StartButton", false)), Step(30, ("StopButton", true))],
        [Is(30, "RunCommand", false), Is(30, "StartTimeoutFault", false), Is(30, "FaultLatched", false), Is(40, "FaultLatched", false)]);
    }

    [Fact]
    public void Simulate_FeedbackAtTheDeadlineCompletesStartupWithoutATimeoutFault()
    {
        var controller = Lower(Options() with { StartFeedbackTimeoutMs = 20 });
        Run(controller,
        [Step(10, ("StartButton", true)), Step(20, ("StartButton", false)), Step(30, ("RunFeedback", true))],
        [Is(30, "RunCommand", true), Is(30, "StartTimeoutFault", false), Is(30, "FaultLatched", false),
            new ScenarioAssertion { AtMs = 30, Variable = controller.StateVariables["Running"], Expected = true }]);
    }

    [Fact]
    public void Simulate_ColdInitializationWithdrawsOutputEvenWithAHeldStartInput()
    {
        var controller = Lower();
        Run(controller, [Step(0, ("StartButton", true))], [Is(0, "RunCommand", false), Is(0, "FaultLatched", false)]);
    }

    private static ConveyorMotorTemplateOptions Options() => new(
        DeviceId: "Motor", DeviceName: "Conveyor motor", SymbolPrefix: "C",
        IncludeEmergencyStopStatusInput: true, EmitFaultIndicatorOutput: true,
        PowerLossPolicy: "cold_start_idle", Executable: true);

    private static EngineeringRequirement[] Requirements() =>
    [new EngineeringRequirement { Id = "R1", Title = "Ordinary conveyor control", Category = RequirementCategory.Sequence }];

    private static StateMachineLoweringResult Lower(ConveyorMotorTemplateOptions? options = null)
    {
        var plan = new ControlProjectPlanner().Plan(new(
            ProjectId: "executable-template", ProjectName: "Executable conveyor", TaskCycleMs: 10,
            Requirements: Requirements(), ConveyorMotorTemplates: [options ?? Options()]));
        Assert.False(plan.HasErrors, string.Join("; ", plan.Diagnostics.Select(diagnostic => diagnostic.Message)));
        var lowered = StateMachineLowerer.Lower(plan.Project, new("SM-Motor", "MAIN", ["R1"], "csm"));
        Assert.True(lowered.Success, string.Join("; ", lowered.Diagnostics.Select(diagnostic => diagnostic.Code + ": " + diagnostic.Message)));
        return lowered;
    }

    private static void Run(StateMachineLoweringResult controller, IReadOnlyList<ScenarioStep> steps, IReadOnlyList<ScenarioAssertion> assertions)
    {
        var result = LadderSimulator.Run(controller.Program!, new VerificationScenario
        {
            ScenarioId = "executable-template-case", CycleMs = 10,
            InitialValues = new Dictionary<string, bool> { ["C_AutoMode"] = true },
            Steps = steps, Assertions = assertions
        }, controller.Project!.Variables);
        Assert.True(result.Passed, string.Join("; ", result.Diagnostics.Select(diagnostic => diagnostic.Message)
            .Concat(result.AssertionResults.Where(assertion => !assertion.Passed).Select(assertion => assertion.ToString()))));
        Assert.All(result.AssertionResults, outcome => Assert.True(outcome.Passed));
    }

    private static ScenarioStep Step(int time, params (string Name, bool Value)[] values) => new()
    {
        AtMs = time, SetInputs = values.ToDictionary(value => "C_" + value.Name, value => value.Value)
    };
    private static ScenarioAssertion Is(int time, string name, bool value) => new()
    {
        AtMs = time, Variable = "C_" + name, Expected = value
    };
}
