using System.Text.Json;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Testing.Scenarios;
using PlcMcp.Engineering.Testing.Simulation;
using Xunit;

namespace PlcMcp.Engineering.Tests;

public sealed class StateMachineLowererTests
{
    [Fact]
    public void Lower_InitializesBeforeTransitions_AndNeverCascadesThroughTwoStatesInOneScan()
    {
        StateMachine machine = Machine(
            [State("Idle", "Run := FALSE"), State("Starting", "Run := TRUE"), State("Running", "Run := TRUE")],
            [Transition("start", "Idle", "Starting", "Start"), Transition("ready", "Starting", "Running", "Ready")]);
        StateMachineLoweringResult lowered = Lower(machine);
        Assert.True(lowered.Success, Errors(lowered));
        Assert.True(LadderValidator.Validate(lowered.Program!, lowered.Project!.Variables).Passed);

        var scenario = new VerificationScenario
        {
            ScenarioId = "single-transition",
            CycleMs = 10,
            InitialValues = new Dictionary<string, bool> { ["Start"] = true, ["Ready"] = true },
            Assertions =
            [
                Is(0, lowered.StateVariables["Idle"], true), Is(0, "Run", false),
                Is(10, lowered.StateVariables["Starting"], true), Is(10, lowered.StateVariables["Running"], false),
                Is(10, "Run", true), Is(20, lowered.StateVariables["Running"], true)
            ]
        };
        var result = LadderSimulator.Run(lowered.Program!, scenario, lowered.Project!.Variables);
        Assert.True(result.Passed, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        Assert.All(result.AssertionResults, outcome => Assert.True(outcome.Passed));
    }

    [Fact]
    public void Lower_LowestPriorityWinsRegardlessOfInputArrayOrder()
    {
        var states = new[] { State("Idle"), State("Running", "Run := TRUE"), State("Fault", "Run := FALSE") };
        var transitions = new[]
        {
            Transition("go", "Idle", "Running", "Start", 10),
            Transition("fault", "Idle", "Fault", "Stop", 1)
        };
        var first = Lower(Machine(states, transitions));
        var reordered = Lower(Machine(states.Reverse().ToArray(), transitions.Reverse().ToArray()));
        Assert.True(first.Success, Errors(first));
        Assert.True(reordered.Success, Errors(reordered));
        Assert.Equal(EngineeringJson.Serialize(first.Program), EngineeringJson.Serialize(reordered.Program));
        Assert.Equal(first.StructuredText, reordered.StructuredText);
        var result = LadderSimulator.Run(first.Program!, new VerificationScenario
        {
            ScenarioId = "priority",
            InitialValues = new Dictionary<string, bool> { ["Start"] = true, ["Stop"] = true },
            Assertions = [Is(10, first.StateVariables["Fault"], true), Is(10, "Run", false)]
        }, first.Project!.Variables);
        Assert.True(result.Passed);
    }

    [Fact]
    public void Lower_ExitThenEntryThenDuringActionsHaveExplicitLastAssignmentPrecedence()
    {
        var lowered = Lower(Machine(
        [
            new StateDefinition { Id = "Idle", Name = "Idle", ExitActions = ["Run := FALSE", "Latch := TRUE"] },
            new StateDefinition { Id = "Next", Name = "Next", EntryActions = ["Run := FALSE"], DuringActions = ["Run := TRUE"] }
        ], [Transition("go", "Idle", "Next", "Start")]));
        Assert.True(lowered.Success, Errors(lowered));
        var result = LadderSimulator.Run(lowered.Program!, new VerificationScenario
        {
            ScenarioId = "actions",
            InitialValues = new Dictionary<string, bool> { ["Start"] = true },
            Assertions = [Is(10, "Run", true), Is(10, "Latch", true), Is(20, "Latch", true)]
        }, lowered.Project!.Variables);
        Assert.True(result.Passed);
    }

    [Fact]
    public void Lower_SelfTransitionRunsExitAndEntryAgain()
    {
        var lowered = Lower(Machine(
        [new StateDefinition { Id = "Idle", Name = "Idle", EntryActions = ["Latch := TRUE"], ExitActions = ["Latch := FALSE"] }],
        [Transition("self", "Idle", "Idle", "Start")]));
        Assert.True(lowered.Success, Errors(lowered));
        var result = LadderSimulator.Run(lowered.Program!, new VerificationScenario
        {
            ScenarioId = "self-transition",
            InitialValues = new Dictionary<string, bool> { ["Start"] = true },
            Assertions = [Is(0, "Latch", true), Is(10, "Latch", true)]
        }, lowered.Project!.Variables);
        Assert.True(result.Passed);
    }

    [Fact]
    public void Lower_CorruptOneHotStateRecoversToInitialWithoutExecutingTransitions()
    {
        var lowered = Lower(Machine([State("Idle", "Run := FALSE"), State("Running", "Run := TRUE")],
            [Transition("go", "Idle", "Running", "Start")]));
        Assert.True(lowered.Success, Errors(lowered));
        var result = LadderSimulator.Run(lowered.Program!, new VerificationScenario
        {
            ScenarioId = "corrupt-state",
            InitialValues = new Dictionary<string, bool>
            {
                ["sm_Initialized"] = true,
                [lowered.StateVariables["Idle"]] = true,
                [lowered.StateVariables["Running"]] = true,
                ["Start"] = true
            },
            Assertions = [Is(0, lowered.StateVariables["Idle"], true), Is(0, lowered.StateVariables["Running"], false), Is(0, "Run", false)]
        }, lowered.Project!.Variables);
        Assert.True(result.Passed);
    }

    [Theory]
    [InlineData("StartTimeoutTimer(2000ms)")]
    [InlineData("ResetStartTimeoutTimer()")]
    [InlineData("Run := Start")]
    [InlineData("Run := TRUE; Latch := TRUE")]
    public void Lower_RejectsEveryUnsupportedActionInsteadOfDroppingIt(string action)
    {
        var lowered = Lower(Machine([new StateDefinition { Id = "Idle", Name = "Idle", EntryActions = [action] }], []));
        Assert.False(lowered.Success);
        Assert.Null(lowered.Program);
        Assert.Contains(lowered.Diagnostics, d => d.Code == "LOWER_ACTION_UNSUPPORTED");
    }

    [Fact]
    public void Lower_RejectsExecutableProseEvenWhenTimeoutIsSupported()
    {
        var lowered = Lower(new StateMachine
        {
            Id = "control", Name = "Control", InitialStateId = "Idle",
            States = [State("Idle"), State("Fault")],
            Transitions = [new StateTransition { Id = "timed", FromStateId = "Idle", ToStateId = "Fault", Condition = "Stop", TimeoutMs = 2000, FailureBehavior = "Latch alarm." }],
            PowerLossPolicy = "Resume previous process position",
            ManualAutoConstraint = "Never run both modes"
        });
        Assert.False(lowered.Success);
        Assert.DoesNotContain(lowered.Diagnostics, d => d.Code.StartsWith("LOWER_TIMEOUT", StringComparison.Ordinal));
        Assert.Contains(lowered.Diagnostics, d => d.Code == "LOWER_FAILURE_BEHAVIOR_UNSUPPORTED");
        Assert.Contains(lowered.Diagnostics, d => d.Code == "LOWER_POWER_LOSS_POLICY_UNSUPPORTED");
        Assert.Contains(lowered.Diagnostics, d => d.Code == "LOWER_MODE_CONSTRAINT_UNSUPPORTED");
    }

    [Fact]
    public void Lower_RejectsEqualPriorityOutgoingTransitions()
    {
        var lowered = Lower(Machine([State("Idle"), State("A"), State("B")],
            [Transition("a", "Idle", "A", "Start"), Transition("b", "Idle", "B", "Stop")]));
        Assert.False(lowered.Success);
        Assert.Contains(lowered.Diagnostics, d => d.Code == "LOWER_AMBIGUOUS_PRIORITY");
    }

    [Theory]
    [InlineData("Start := TRUE", "LOWER_ACTION_DIRECTION")]
    [InlineData("Count := FALSE", "LOWER_ACTION_TYPE")]
    [InlineData("Missing := TRUE", "LOWER_ACTION_VARIABLE")]
    public void Lower_ValidatesActionTarget(string action, string code)
    {
        var lowered = Lower(Machine([State("Idle", action)], []));
        Assert.False(lowered.Success);
        Assert.Contains(lowered.Diagnostics, d => d.Code == code);
    }

    [Theory]
    [InlineData("Start > 1")]
    [InlineData("Missing")]
    [InlineData("Start; Run := TRUE")]
    public void Lower_RejectsInvalidTransitionExpression(string condition)
    {
        var lowered = Lower(Machine([State("Idle"), State("Next")], [Transition("go", "Idle", "Next", condition)]));
        Assert.False(lowered.Success);
        Assert.Null(lowered.Program);
    }

    [Fact]
    public void Lower_NormalizesExplicitBooleanOperatorSpellingsAndConstants()
    {
        var lowered = Lower(Machine([State("Idle"), State("Next", "Run := TRUE")],
            [Transition("go", "Idle", "Next", "!Stop && (Start || FALSE)")]));
        Assert.True(lowered.Success, Errors(lowered));
        var result = LadderSimulator.Run(lowered.Program!, new VerificationScenario
        {
            ScenarioId = "operator-spellings",
            InitialValues = new Dictionary<string, bool> { ["Start"] = true },
            Assertions = [Is(10, "Run", true)]
        }, lowered.Project!.Variables);
        Assert.True(result.Passed);
    }

    [Fact]
    public void Lower_ConditionsCannotReferenceGeneratedPrivateMemory()
    {
        var lowered = Lower(Machine([State("Idle"), State("Next")],
            [Transition("go", "Idle", "Next", "sm_Initialized")]));
        Assert.False(lowered.Success);
        Assert.Contains(lowered.Diagnostics, diagnostic => diagnostic.Code == "LOWER_CONDITION_VARIABLE");
    }

    [Fact]
    public void Lower_PreservesProjectAndUnconfirmedAddresses_AndReservesGeneratedSymbols()
    {
        var project = Project(Machine([State("Idle")], []));
        string before = EngineeringJson.Serialize(project);
        var lowered = StateMachineLowerer.Lower(project, Request());
        Assert.True(lowered.Success, Errors(lowered));
        Assert.Equal(before, EngineeringJson.Serialize(project));
        Assert.All(lowered.Project!.Variables, v => Assert.Null(v.Address));
        Assert.All(lowered.Project.Variables.Where(v => v.Symbol.StartsWith("sm_", StringComparison.Ordinal)), v =>
        {
            Assert.False(v.Retain);
            Assert.Equal(EngineeringVariableDirection.Internal, v.Direction);
            Assert.Equal(JsonValueKind.False, v.InitialValue!.Value.ValueKind);
        });
        Assert.All(lowered.Program!.Networks.SelectMany(n => n.Nodes), n => Assert.Equal(new[] { "REQ-1" }, n.SourceRequirementIds));

        var collision = StateMachineLowerer.Lower(Project(project.StateMachines[0],
            new EngineeringVariable { Symbol = "SM_INITIALIZED", DataType = PlcDataType.Bool }), Request());
        Assert.False(collision.Success);
        Assert.Contains(collision.Diagnostics, d => d.Code == "LOWER_SYMBOL_COLLISION");
    }

    [Fact]
    public void Lower_RequiresKnownTraceIds_AndHonorsExplicitScope()
    {
        var project = Project(Machine([State("Idle")], []));
        var result = StateMachineLowerer.Lower(project, Request() with { SourceRequirementIds = ["unknown"] });
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "LOWER_TRACE_UNKNOWN");
        result = StateMachineLowerer.Lower(project, Request() with { MachineId = "missing" });
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "LOWER_MACHINE_UNKNOWN");
    }

    [Fact]
    public void Lower_RejectsNullActionCollections_AndHardBudgets()
    {
        var invalidShape = Lower(Machine([new StateDefinition { Id = "Idle", Name = "Idle", EntryActions = null! }], []));
        Assert.False(invalidShape.Success);
        Assert.Contains(invalidShape.Diagnostics, d => d.Code == "LOWER_SHAPE");
        var oversized = Lower(Machine(Enumerable.Range(0, 20).Select(i => State(i == 0 ? "Idle" : "S" + i)).ToArray(), []));
        Assert.False(oversized.Success);
        Assert.Contains(oversized.Diagnostics, d => d.Code == "LOWER_BUDGET");
    }

    [Fact]
    public void Lower_TonStartsInTheEntryScanAndExpiresAtTheExactTwoSecondBoundary()
    {
        var lowered = Lower(TimedMachine(2000));
        Assert.True(lowered.Success, Errors(lowered));
        LogicTimerOnSpecification timer = Assert.Single(lowered.GenerationRequest!.Timers);
        Assert.Equal(2000, timer.PresetMs);
        Assert.DoesNotContain(lowered.Project!.Variables, variable => variable.Symbol == timer.TimerInstance);
        Assert.Contains(timer.TimerInstance + " : TON;", lowered.StructuredText!, StringComparison.Ordinal);
        Assert.Contains("T#2000ms", lowered.StructuredText!, StringComparison.Ordinal);
        var timerNode = Assert.Single(lowered.Program!.Networks.SelectMany(network => network.Nodes), node => node.Kind == LadderElementKind.TimerOn);
        Assert.Equal("2000", timerNode.Parameters["presetMs"]);
        Assert.Equal(timer.OutputVariable, timerNode.Variable);
        var result = LadderSimulator.Run(lowered.Program!, new VerificationScenario
        {
            ScenarioId = "exact-two-second-timeout",
            Steps = [new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["Start"] = true } }],
            Assertions =
            [
                Is(0, "Run", false), Is(10, "Run", true),
                Is(2000, lowered.StateVariables["Waiting"], true), Is(2000, "Run", true), Is(2000, "Latch", false),
                Is(2010, lowered.StateVariables["Fault"], true), Is(2010, "Run", false), Is(2010, "Latch", true),
                Is(2020, timer.OutputVariable, false)
            ]
        }, lowered.Project.Variables);
        Assert.True(result.Passed, string.Join("; ", result.Diagnostics.Select(diagnostic => diagnostic.Message)));
        Assert.All(result.AssertionResults, outcome => Assert.True(outcome.Passed));
    }

    [Fact]
    public void Lower_TonResetsWhenItsConditionBecomesFalse()
    {
        var lowered = Lower(TimedMachine(20));
        Assert.True(lowered.Success, Errors(lowered));
        var result = LadderSimulator.Run(lowered.Program!, new VerificationScenario
        {
            ScenarioId = "timer-condition-reset",
            Steps =
            [
                new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["Start"] = true } },
                new ScenarioStep { AtMs = 20, SetInputs = new Dictionary<string, bool> { ["Ready"] = true } },
                new ScenarioStep { AtMs = 30, SetInputs = new Dictionary<string, bool> { ["Ready"] = false } }
            ],
            Assertions = [Is(40, lowered.StateVariables["Waiting"], true), Is(40, "Latch", false), Is(50, lowered.StateVariables["Fault"], true)]
        }, lowered.Project!.Variables);
        Assert.True(result.Passed);
    }

    [Fact]
    public void Lower_TonResetsAcrossLeavingAndReenteringItsSourceState()
    {
        var lowered = Lower(TimedMachine(30));
        Assert.True(lowered.Success, Errors(lowered));
        var result = LadderSimulator.Run(lowered.Program!, new VerificationScenario
        {
            ScenarioId = "timer-state-reentry",
            Steps =
            [
                new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["Start"] = true } },
                new ScenarioStep { AtMs = 20, SetInputs = new Dictionary<string, bool> { ["Stop"] = true } },
                new ScenarioStep { AtMs = 30, SetInputs = new Dictionary<string, bool> { ["Stop"] = false } }
            ],
            Assertions = [Is(20, lowered.StateVariables["Idle"], true), Is(30, lowered.StateVariables["Waiting"], true),
                Is(50, "Latch", false), Is(60, lowered.StateVariables["Fault"], true)]
        }, lowered.Project!.Variables);
        Assert.True(result.Passed);
    }

    [Fact]
    public void Lower_HigherPriorityUntimedTransitionWinsOnTheExpiryScan()
    {
        var lowered = Lower(TimedMachine(20));
        Assert.True(lowered.Success, Errors(lowered));
        var result = LadderSimulator.Run(lowered.Program!, new VerificationScenario
        {
            ScenarioId = "timer-expiry-priority",
            Steps =
            [
                new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["Start"] = true } },
                new ScenarioStep { AtMs = 30, SetInputs = new Dictionary<string, bool> { ["Stop"] = true } }
            ],
            Assertions = [Is(30, lowered.StateVariables["Idle"], true), Is(30, "Latch", false), Is(30, "Run", false)]
        }, lowered.Project!.Variables);
        Assert.True(result.Passed);
    }

    [Fact]
    public void Lower_RejectsTimedInitialStateToGuaranteeRecoveryResetsTimers()
    {
        var machine = new StateMachine
        {
            Id = "control", Name = "Control", InitialStateId = "Idle",
            States = [State("Idle", "Run := TRUE"), State("Fault", "Run := FALSE")],
            Transitions = [Transition("timeout", "Idle", "Fault", "TRUE", timeoutMs: 20)]
        };
        var lowered = Lower(machine);
        Assert.False(lowered.Success);
        Assert.Null(lowered.Program);
        Assert.Contains(lowered.Diagnostics, diagnostic => diagnostic.Code == "LOWER_TIMED_INITIAL_STATE");
    }

    [Theory]
    [InlineData(0, "LOWER_TIMEOUT_INVALID")]
    [InlineData(-1, "LOWER_TIMEOUT_INVALID")]
    [InlineData(3600001, "LOWER_TIMEOUT_BUDGET")]
    [InlineData(86400001, "LOWER_TIMEOUT_BUDGET")]
    [InlineData(int.MaxValue, "LOWER_TIMEOUT_BUDGET")]
    public void Lower_RejectsInvalidOrOverBudgetTimeout(int timeout, string code)
    {
        var lowered = Lower(TimedMachine(timeout));
        Assert.False(lowered.Success);
        Assert.Null(lowered.Program);
        Assert.Contains(lowered.Diagnostics, diagnostic => diagnostic.Code == code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Lower_RejectsTimedEntryDependenciesInsteadOfStartingTimersSpeculatively(bool timedEntry)
    {
        var lowered = Lower(Machine([State("Idle"), State("Waiting"), State("Fault")],
        [
            Transition("idle-timeout", "Idle", "Fault", "Start", priority: 2, timeoutMs: 20),
            Transition("enter", "Idle", "Waiting", "Start", priority: 1, timeoutMs: timedEntry ? 10 : null),
            Transition("waiting-timeout", "Waiting", "Fault", "Ready", timeoutMs: 30)
        ]));
        Assert.False(lowered.Success);
        Assert.Contains(lowered.Diagnostics, diagnostic => diagnostic.Code == "LOWER_TIMED_ENTRY_DEPENDENCY");
    }

    [Fact]
    public void Lower_RejectsLowerPriorityUntimedExitsFromTimedSource()
    {
        var lowered = Lower(Machine([State("Idle"), State("Waiting"), State("Fault")],
        [
            Transition("enter", "Idle", "Waiting", "Start"),
            Transition("timeout", "Waiting", "Fault", "NOT Ready", priority: 1, timeoutMs: 20),
            Transition("late-stop", "Waiting", "Idle", "Stop", priority: 2)
        ]));
        Assert.False(lowered.Success);
        Assert.Contains(lowered.Diagnostics, diagnostic => diagnostic.Code == "LOWER_TIMED_EXIT_PRIORITY");
    }

    [Fact]
    public void Lower_TimedOutputAndInstanceSymbolsAreReserved()
    {
        foreach (string symbol in new[] { "sm_Timer01", "sm_TimerQ01" })
        {
            var lowered = StateMachineLowerer.Lower(Project(Machine([State("Idle"), State("Waiting"), State("Fault")],
                [Transition("enter", "Idle", "Waiting", "Start"), Transition("timeout", "Waiting", "Fault", "NOT Ready", timeoutMs: 20)]),
                new EngineeringVariable { Symbol = symbol, DataType = PlcDataType.Bool }), Request());
            Assert.False(lowered.Success);
            Assert.Contains(lowered.Diagnostics, diagnostic => diagnostic.Code == "LOWER_SYMBOL_COLLISION");
        }
    }

    [Fact]
    public void Lower_RejectsTimedExitWithDirectUntimedReturn()
    {
        var lowered = Lower(Machine([State("Idle"), State("Waiting"), State("Fault")],
        [
            Transition("enter", "Idle", "Waiting", "Start"),
            Transition("timeout", "Waiting", "Fault", "NOT Ready", timeoutMs: 20),
            Transition("return", "Fault", "Waiting", "Stop")
        ]));
        Assert.False(lowered.Success);
        Assert.Contains(lowered.Diagnostics, diagnostic => diagnostic.Code == "LOWER_TIMED_REENTRY_DEPENDENCY");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Lower_ZeroOrMultiHotRecoveryClearsElapsedTimeBeforeReenteringTimedState(bool multiHot)
    {
        var lowered = Lower(TimedMachine(20));
        Assert.True(lowered.Success, Errors(lowered));
        LogicTimerOnSpecification timer = Assert.Single(lowered.GenerationRequest!.Timers);
        // A test-only trailing SET/RESET network injects an image fault while the TON is counting.
        // Scenario steps remain ordinary inputs; they never write the controller's coil image.
        var injected = new LadderProgram
        {
            ProgramId = lowered.Program!.ProgramId,
            Networks = lowered.Program.Networks.Concat(new[]
            {
                new LadderNetwork
                {
                    Id = "TEST_FAULT_INJECTION",
                    Nodes =
                    [
                        new LadderNode { Id = "rail", Kind = LadderElementKind.PowerRailLeft },
                        new LadderNode { Id = "inject", Kind = LadderElementKind.NormallyOpenContact, Variable = "Corrupt" },
                        new LadderNode
                        {
                            Id = "fault", Kind = multiHot ? LadderElementKind.SetCoil : LadderElementKind.ResetCoil,
                            Variable = lowered.StateVariables[multiHot ? "Idle" : "Waiting"]
                        },
                        new LadderNode { Id = "right", Kind = LadderElementKind.PowerRailRight }
                    ],
                    Connections =
                    [
                        new LadderConnection("w1", "rail", "out", "inject", "in"),
                        new LadderConnection("w2", "inject", "out", "fault", "in"),
                        new LadderConnection("w3", "fault", "out", "right", "in")
                    ]
                }
            }).ToArray()
        };
        var result = LadderSimulator.Run(injected, new VerificationScenario
        {
            ScenarioId = multiHot ? "multi-hot-timer-recovery" : "zero-hot-timer-recovery",
            Steps =
            [
                new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["Start"] = true } },
                new ScenarioStep { AtMs = 20, SetInputs = new Dictionary<string, bool> { ["Corrupt"] = true } },
                new ScenarioStep { AtMs = 30, SetInputs = new Dictionary<string, bool> { ["Corrupt"] = false } }
            ],
            Assertions =
            [
                Is(30, lowered.StateVariables["Idle"], true), Is(30, timer.OutputVariable, false), Is(30, "Run", false),
                Is(40, lowered.StateVariables["Waiting"], true), Is(50, "Latch", false),
                Is(60, lowered.StateVariables["Fault"], true), Is(60, "Latch", true)
            ]
        }, lowered.Project!.Variables);
        Assert.True(result.Passed, string.Join("; ", result.Diagnostics.Select(diagnostic => diagnostic.Message)));
        Assert.All(result.AssertionResults, outcome => Assert.True(outcome.Passed));
    }

    [Fact]
    public void Lower_TimedProgramRemainsDeterministicWhenStatesAndTransitionsAreReordered()
    {
        var machine = TimedMachine(20);
        var first = Lower(machine);
        var second = Lower(new StateMachine
        {
            Id = machine.Id, Name = machine.Name, InitialStateId = machine.InitialStateId,
            States = machine.States.Reverse().ToArray(), Transitions = machine.Transitions.Reverse().ToArray()
        });
        Assert.True(first.Success, Errors(first));
        Assert.True(second.Success, Errors(second));
        Assert.Equal(EngineeringJson.Serialize(first.Program), EngineeringJson.Serialize(second.Program));
        Assert.Equal(first.StructuredText, second.StructuredText);
        Assert.All(first.Program!.Networks.SelectMany(network => network.Nodes), node => Assert.Equal(new[] { "REQ-1" }, node.SourceRequirementIds));
    }

    [Fact]
    public void Lower_TransitionActionsExecuteAfterExitBeforeEntryAndDuring()
    {
        var lowered = Lower(Machine(
        [
            new StateDefinition { Id = "Idle", Name = "Idle", ExitActions = ["Run := FALSE", "Latch := TRUE"] },
            new StateDefinition { Id = "Next", Name = "Next", EntryActions = ["Run := FALSE"], DuringActions = ["Run := TRUE"] }
        ], [Transition("go", "Idle", "Next", "Start", actions: ["Run := FALSE", "Latch := FALSE"])]));
        Assert.True(lowered.Success, Errors(lowered));
        var result = LadderSimulator.Run(lowered.Program!, new VerificationScenario
        {
            ScenarioId = "transition-actions",
            InitialValues = new Dictionary<string, bool> { ["Start"] = true },
            Assertions = [Is(10, "Run", true), Is(10, "Latch", false)]
        }, lowered.Project!.Variables);
        Assert.True(result.Passed);
    }

    [Fact]
    public void Lower_RejectsUnsupportedTransitionActionAndNullActionList()
    {
        var lowered = Lower(Machine([State("Idle"), State("Next")],
            [Transition("go", "Idle", "Next", "Start", actions: ["StartTimeoutTimer(2000ms)"])]));
        Assert.False(lowered.Success);
        Assert.Contains(lowered.Diagnostics, diagnostic => diagnostic.Code == "LOWER_ACTION_UNSUPPORTED");
        lowered = Lower(Machine([State("Idle"), State("Next")],
            [new StateTransition { Id = "go", FromStateId = "Idle", ToStateId = "Next", Condition = "Start", Actions = null! }]));
        Assert.False(lowered.Success);
        Assert.Contains(lowered.Diagnostics, diagnostic => diagnostic.Code == "LOWER_SHAPE");
    }

    [Fact]
    public void Lower_ColdStartIdleRequiresOutputClearingAndNonFaultInitialState()
    {
        var valid = new StateMachine
        {
            Id = "control", Name = "Control", InitialStateId = "Idle", PowerLossPolicy = "cold_start_idle",
            States = [State("Idle", "Run := FALSE"), State("Next", "Run := TRUE")],
            Transitions = [Transition("go", "Idle", "Next", "Start")]
        };
        Assert.True(Lower(valid).Success);
        foreach (StateDefinition initial in new[]
        {
            State("Idle"), State("Idle", "Run := TRUE"),
            new StateDefinition { Id = "Idle", Name = "Idle", IsFault = true, DuringActions = ["Run := FALSE"] }
        })
        {
            var lowered = Lower(new StateMachine
            {
                Id = valid.Id, Name = valid.Name, InitialStateId = valid.InitialStateId, PowerLossPolicy = valid.PowerLossPolicy,
                States = [initial, valid.States[1]], Transitions = valid.Transitions
            });
            Assert.False(lowered.Success);
            Assert.Contains(lowered.Diagnostics, diagnostic => diagnostic.Code == "LOWER_COLD_START_OUTPUTS");
        }
    }

    [Fact]
    public void Lower_TransitionActionsSerializeAndPassTheProjectRuntimeSchema()
    {
        var project = Project(Machine([State("Idle"), State("Next")],
            [Transition("go", "Idle", "Next", "Start", actions: ["Latch := TRUE"])]));
        string json = EngineeringJson.Serialize(project);
        var roundTrip = EngineeringJson.Deserialize<EngineeringProject>(json)!;
        Assert.Equal(new[] { "Latch := TRUE" }, roundTrip.StateMachines[0].Transitions[0].Actions);
        var schema = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Project, json);
        Assert.True(schema.Passed, string.Join("; ", schema.Diagnostics.Select(diagnostic => diagnostic.Message)));
    }

    [Fact]
    public void Lower_ReportsOtherControllersAndExternalInterlocksAsUncompiled()
    {
        var source = Project(Machine([State("Idle"), State("Running", "Run := TRUE")],
            [Transition("go", "Idle", "Running", "Start")]));
        var project = new EngineeringProject
        {
            ProjectId = source.ProjectId, Name = source.Name, Variables = source.Variables, Requirements = source.Requirements,
            StateMachines = [source.StateMachines[0], new StateMachine
            {
                Id = "other", Name = "Other controller", InitialStateId = "Idle", States = [State("Idle")]
            }],
            Devices = [new EngineeringDevice { Id = "motor", Name = "Motor", CommandVariables = ["Run"], FeedbackVariables = ["Ready"] }],
            Interlocks = [new InterlockDefinition { Id = "external-stop", Name = "Stop interlock", Condition = "Stop", InhibitActions = ["Run := FALSE"] }],
            Alarms = [new AlarmDefinition { Id = "external-alarm", Name = "External alarm", Trigger = "Stop" }]
        };
        var lowered = StateMachineLowerer.Lower(project, Request());
        Assert.True(lowered.Success, Errors(lowered));
        Assert.Equal("control", lowered.CompiledMachineId);
        Assert.Equal(new[] { "alarm:external-alarm", "device:motor", "interlock:external-stop", "stateMachine:other" }, lowered.UncompiledObjectIds);
        Assert.Equal(4, lowered.UncompiledObjectCount);
        Assert.False(lowered.UncompiledObjectListTruncated);
        Assert.Contains(lowered.Diagnostics, diagnostic => diagnostic.Code == "LOWER_PARTIAL_SCOPE" && diagnostic.Severity == PlcMcp.Engineering.Models.DiagnosticSeverity.Warning);
        Assert.DoesNotContain(lowered.Program!.Networks.SelectMany(network => network.Nodes), node => node.Variable == "Stop");
    }

    [Fact]
    public void Lower_UncompiledObjectManifestIsBoundedAndReportsOmissions()
    {
        var source = Project(Machine([State("Idle")], []));
        var project = new EngineeringProject
        {
            ProjectId = source.ProjectId, Name = source.Name, Variables = source.Variables, Requirements = source.Requirements,
            StateMachines = source.StateMachines,
            Interlocks = Enumerable.Range(0, 101).Select(index => new InterlockDefinition
            {
                Id = "I" + index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture), Name = "External interlock", Condition = "Stop"
            }).ToArray()
        };
        var lowered = StateMachineLowerer.Lower(project, Request());
        Assert.True(lowered.Success, Errors(lowered));
        Assert.Equal(101, lowered.UncompiledObjectCount);
        Assert.Equal(100, lowered.UncompiledObjectIds.Count);
        Assert.True(lowered.UncompiledObjectListTruncated);
        Assert.Single(lowered.Diagnostics, diagnostic => diagnostic.Code == "LOWER_PARTIAL_SCOPE");
    }

    [Fact]
    public void Lower_UserStInitialValuesRequireExplicitSimulatorSeeds()
    {
        var project = Project(Machine([State("Idle"), State("Running", "Run := TRUE")],
            [Transition("go", "Idle", "Running", "Seed")]),
            new EngineeringVariable
            {
                Symbol = "Seed", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input,
                InitialValue = JsonSerializer.SerializeToElement(true)
            });
        var lowered = StateMachineLowerer.Lower(project, Request());
        Assert.True(lowered.Success, Errors(lowered));
        Assert.Contains("Seed : BOOL := TRUE;", lowered.StructuredText, StringComparison.Ordinal);
        var unseeded = LadderSimulator.Run(lowered.Program!, new VerificationScenario
        {
            ScenarioId = "unseeded-model-initial-value",
            Assertions = [Is(10, lowered.StateVariables["Idle"], true), Is(10, "Run", false)]
        }, lowered.Project!.Variables);
        Assert.True(unseeded.Passed);
        var seeded = LadderSimulator.Run(lowered.Program!, new VerificationScenario
        {
            ScenarioId = "explicit-st-compatible-initial-value",
            InitialValues = new Dictionary<string, bool> { ["Seed"] = true },
            Assertions = [Is(10, lowered.StateVariables["Running"], true), Is(10, "Run", true)]
        }, lowered.Project!.Variables);
        Assert.True(seeded.Passed);
    }

    private static StateMachineLoweringRequest Request() => new("control", "MAIN", ["REQ-1"]);
    private static StateMachineLoweringResult Lower(StateMachine machine) => StateMachineLowerer.Lower(Project(machine), Request());
    private static StateDefinition State(string id, params string[] actions) => new() { Id = id, Name = id, DuringActions = actions };
    private static StateTransition Transition(string id, string from, string to, string condition, int priority = 1,
        int? timeoutMs = null, IReadOnlyList<string>? actions = null)
        => new() { Id = id, FromStateId = from, ToStateId = to, Condition = condition, Priority = priority, TimeoutMs = timeoutMs, Actions = actions ?? Array.Empty<string>() };
    private static StateMachine TimedMachine(int timeoutMs) => Machine(
        [State("Idle", "Run := FALSE"), State("Waiting", "Run := TRUE"), State("Fault", "Run := FALSE")],
        [Transition("start", "Idle", "Waiting", "Start AND NOT Stop"),
            Transition("cancel", "Waiting", "Idle", "Stop", priority: 1),
            Transition("timeout", "Waiting", "Fault", "NOT Ready", priority: 2, timeoutMs: timeoutMs, actions: ["Latch := TRUE"])]);
    private static StateMachine Machine(IReadOnlyList<StateDefinition> states, IReadOnlyList<StateTransition> transitions)
        => new() { Id = "control", Name = "Control", InitialStateId = "Idle", States = states, Transitions = transitions };
    private static EngineeringProject Project(StateMachine machine, params EngineeringVariable[] extra) => new()
    {
        ProjectId = "state-demo", Name = "State Demo", TaskCycleMs = 10,
        Requirements = [new EngineeringRequirement { Id = "REQ-1", Title = "State control", Category = RequirementCategory.Sequence }],
        StateMachines = [machine],
        Variables = new[]
        {
            new EngineeringVariable { Symbol = "Start", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "Stop", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "Ready", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
            new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output },
            new EngineeringVariable { Symbol = "Latch", DataType = PlcDataType.Bool },
            new EngineeringVariable { Symbol = "Count", DataType = PlcDataType.Int16 }
        }.Concat(extra).ToArray()
    };
    private static ScenarioAssertion Is(int time, string symbol, bool expected) => new() { AtMs = time, Variable = symbol, Expected = expected };
    private static string Errors(StateMachineLoweringResult result) => string.Join("; ", result.Diagnostics.Select(d => d.Code + ": " + d.Message));
}
