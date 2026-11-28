using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Testing.Scenarios;
using PlcMcp.Engineering.Testing.Simulation;

namespace PlcMcp.Engineering.Tests;

/// <summary>
/// Level 1 deterministic simulation slice tests: series/parallel Boolean logic, stop/interlock
/// latching, explicit set/reset scan semantics, assertion failure reporting, invalid references,
/// unsupported node rejection, timing and budget guards, and replay repeatability.
/// </summary>
public sealed class LadderSimulationTests
{
    [Fact]
    public void Series_contacts_drive_coil_only_when_all_close()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("b", LadderElementKind.NormallyOpenContact, "B"),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "a"), Conn("w2", "a", "b"), Conn("w3", "b", "coil"));

        var scenario = new VerificationScenario
        {
            ScenarioId = "series-001",
            CycleMs = 10,
            DurationMs = 200,
            InitialValues = new Dictionary<string, bool> { ["A"] = true, ["B"] = false },
            Steps = new[] { new ScenarioStep { AtMs = 100, SetInputs = new Dictionary<string, bool> { ["B"] = true } } },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 50, Variable = "Y", Expected = false },
                new ScenarioAssertion { AtMs = 150, Variable = "Y", Expected = true }
            }
        };

        var result = LadderSimulator.Run(program, scenario, BoolVars("A", "B", "Y"));

        Assert.True(result.Passed);
        Assert.Equal(21, result.ScanCount);
        Assert.Equal(2, result.AssertionResults.Count);
        Assert.All(result.AssertionResults, x => Assert.True(x.Passed));
        Assert.True(result.FinalValues["Y"]);
    }

    [Fact]
    public void Parallel_branches_drive_coil_when_any_closes()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("b", LadderElementKind.NormallyOpenContact, "B"),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "a"), Conn("w2", "rail", "b"), Conn("w3", "a", "coil"), Conn("w4", "b", "coil"));

        var scenario = new VerificationScenario
        {
            ScenarioId = "parallel-001",
            CycleMs = 10,
            DurationMs = 50,
            InitialValues = new Dictionary<string, bool> { ["A"] = false, ["B"] = true },
            Assertions = new[] { new ScenarioAssertion { AtMs = 10, Variable = "Y", Expected = true } }
        };

        var result = LadderSimulator.Run(program, scenario, BoolVars("A", "B", "Y"));

        Assert.True(result.Passed);
        Assert.True(result.FinalValues["Y"]);

        var bothOpen = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "parallel-002",
            CycleMs = 10,
            DurationMs = 20,
            InitialValues = new Dictionary<string, bool> { ["A"] = false, ["B"] = false }
        }, BoolVars("A", "B", "Y"));
        Assert.False(bothOpen.FinalValues["Y"]);
    }

    [Fact]
    public void Latched_motor_holds_start_and_drops_when_estop_open()
    {
        // rail --[/EStop]--+--[--Start--]--+--( ConveyorRun )
        //                  +--[--Run-----]+
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("estop", LadderElementKind.NormallyClosedContact, "EStop"),
            Node("start", LadderElementKind.NormallyOpenContact, "StartButton"),
            Node("latch", LadderElementKind.NormallyOpenContact, "ConveyorRun"),
            Node("coil", LadderElementKind.OutputCoil, "ConveyorRun")),
            Conn("w1", "rail", "estop"), Conn("w2", "estop", "start"), Conn("w3", "estop", "latch"),
            Conn("w4", "start", "coil"), Conn("w5", "latch", "coil"));

        var scenario = new VerificationScenario
        {
            ScenarioId = "conveyor-start-stop-001",
            CycleMs = 10,
            DurationMs = 420,
            InitialValues = new Dictionary<string, bool> { ["EStop"] = false, ["StartButton"] = false },
            Steps = new[]
            {
                new ScenarioStep { AtMs = 100, SetInputs = new Dictionary<string, bool> { ["StartButton"] = true } },
                new ScenarioStep { AtMs = 200, SetInputs = new Dictionary<string, bool> { ["StartButton"] = false } },
                new ScenarioStep { AtMs = 350, SetInputs = new Dictionary<string, bool> { ["EStop"] = true } }
            },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 150, Variable = "ConveyorRun", Expected = true },
                new ScenarioAssertion { AtMs = 250, Variable = "ConveyorRun", Expected = true },
                new ScenarioAssertion { AtMs = 420, Variable = "ConveyorRun", Expected = false }
            }
        };

        var result = LadderSimulator.Run(program, scenario, BoolVars("EStop", "StartButton", "ConveyorRun"));

        Assert.True(result.Passed);
        Assert.Equal(3, result.AssertionResults.Count);
        Assert.All(result.AssertionResults, x => Assert.True(x.Passed));
        Assert.True(result.Trace.Single(x => x.TimeMs == 150).Values["ConveyorRun"]);
        Assert.True(result.Trace.Single(x => x.TimeMs == 340).Values["ConveyorRun"]);
        Assert.False(result.Trace.Single(x => x.TimeMs == 350).Values["ConveyorRun"]);
        Assert.False(result.FinalValues["ConveyorRun"]);
    }

    [Fact]
    public void Negated_contact_conducts_only_while_variable_false()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("nc", LadderElementKind.NormallyClosedContact, "A"),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "nc"), Conn("w2", "nc", "coil"));

        var scenario = new VerificationScenario
        {
            ScenarioId = "nc-001",
            CycleMs = 10,
            DurationMs = 30,
            InitialValues = new Dictionary<string, bool> { ["A"] = true },
            Steps = new[] { new ScenarioStep { AtMs = 20, SetInputs = new Dictionary<string, bool> { ["A"] = false } } },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 10, Variable = "Y", Expected = false },
                new ScenarioAssertion { AtMs = 30, Variable = "Y", Expected = true }
            }
        };

        var result = LadderSimulator.Run(program, scenario);

        Assert.True(result.Passed);
        Assert.All(result.AssertionResults, x => Assert.True(x.Passed));
    }

    [Fact]
    public void Set_coil_holds_output_after_the_set_pulse_ends()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("a", LadderElementKind.NormallyOpenContact, "Ack"),
            Node("coil", LadderElementKind.SetCoil, "Done")),
            Conn("w1", "rail", "a"), Conn("w2", "a", "coil"));

        var scenario = new VerificationScenario
        {
            ScenarioId = "set-001",
            CycleMs = 10,
            DurationMs = 150,
            InitialValues = new Dictionary<string, bool> { ["Ack"] = false },
            Steps = new[]
            {
                new ScenarioStep { AtMs = 50, SetInputs = new Dictionary<string, bool> { ["Ack"] = true } },
                new ScenarioStep { AtMs = 100, SetInputs = new Dictionary<string, bool> { ["Ack"] = false } }
            },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 40, Variable = "Done", Expected = false },
                new ScenarioAssertion { AtMs = 150, Variable = "Done", Expected = true }
            }
        };

        var result = LadderSimulator.Run(program, scenario);

        Assert.True(result.Passed);
        Assert.True(result.FinalValues["Done"]);
    }

    [Fact]
    public void Set_and_reset_in_one_scan_follow_documented_graph_order()
    {
        // Set rung appears before reset rung in IR order: reset is applied later in the scan and wins.
        var setFirst = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("s", LadderElementKind.NormallyOpenContact, "SetCmd"),
            Node("sc", LadderElementKind.SetCoil, "Fault"),
            Node("r", LadderElementKind.NormallyOpenContact, "ResetCmd"),
            Node("rc", LadderElementKind.ResetCoil, "Fault")),
            Conn("w1", "rail", "s"), Conn("w2", "s", "sc"), Conn("w3", "rail", "r"), Conn("w4", "r", "rc"));

        var both = new VerificationScenario
        {
            ScenarioId = "sr-both",
            CycleMs = 10,
            DurationMs = 40,
            InitialValues = new Dictionary<string, bool> { ["SetCmd"] = true, ["ResetCmd"] = true },
            Assertions = new[] { new ScenarioAssertion { AtMs = 20, Variable = "Fault", Expected = false } }
        };

        var result = LadderSimulator.Run(setFirst, both);
        Assert.True(result.Passed);
        Assert.False(result.FinalValues["Fault"]);

        // Reset rung first in IR order: the later set write wins instead.
        var resetFirst = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("r", LadderElementKind.NormallyOpenContact, "ResetCmd"),
            Node("rc", LadderElementKind.ResetCoil, "Fault"),
            Node("s", LadderElementKind.NormallyOpenContact, "SetCmd"),
            Node("sc", LadderElementKind.SetCoil, "Fault")),
            Conn("w1", "rail", "r"), Conn("w2", "r", "rc"), Conn("w3", "rail", "s"), Conn("w4", "s", "sc"));

        var inverted = LadderSimulator.Run(resetFirst, new VerificationScenario
        {
            ScenarioId = "sr-both-inverted",
            CycleMs = 10,
            DurationMs = 40,
            InitialValues = new Dictionary<string, bool> { ["SetCmd"] = true, ["ResetCmd"] = true },
            Assertions = new[] { new ScenarioAssertion { AtMs = 20, Variable = "Fault", Expected = true } }
        });
        Assert.True(inverted.Passed);
        Assert.True(inverted.FinalValues["Fault"]);
    }

    [Fact]
    public void Branch_and_branch_join_conduct_when_any_path_closes()
    {
        // rail --[Branch]--> A -->[BranchJoin]--( Y )
        //              \--> B --/
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("br", LadderElementKind.Branch),
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("b", LadderElementKind.NormallyOpenContact, "B"),
            Node("jb", LadderElementKind.BranchJoin),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "br"), Conn("w2", "br", "a"), Conn("w3", "br", "b"),
            Conn("w4", "a", "jb"), Conn("w5", "b", "jb"), Conn("w6", "jb", "coil"));

        var oneClosed = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "branch-001",
            CycleMs = 10,
            DurationMs = 20,
            InitialValues = new Dictionary<string, bool> { ["A"] = true, ["B"] = false },
            Assertions = new[] { new ScenarioAssertion { AtMs = 20, Variable = "Y", Expected = true } }
        });
        Assert.True(oneClosed.Passed);
        Assert.True(oneClosed.FinalValues["Y"]);

        var noneClosed = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "branch-002",
            CycleMs = 10,
            DurationMs = 20,
            InitialValues = new Dictionary<string, bool> { ["A"] = false, ["B"] = false }
        });
        Assert.True(noneClosed.Passed);
        Assert.False(noneClosed.FinalValues["Y"]);
    }

    [Fact]
    public void Coil_writes_follow_network_order_across_networks()
    {
        // N1: A --( Y )   N2: /A --( Y ). Networks evaluate in IR order, so within one scan the
        // later network's OutputCoil write wins.
        var n1 = new LadderNetwork
        {
            Id = "N1",
            Nodes = new[]
            {
                Node("rail1", LadderElementKind.PowerRailLeft),
                Node("a", LadderElementKind.NormallyOpenContact, "A"),
                Node("coil1", LadderElementKind.OutputCoil, "Y")
            },
            Connections = new[] { Conn("w1", "rail1", "a"), Conn("w2", "a", "coil1") }
        };
        var n2 = new LadderNetwork
        {
            Id = "N2",
            Nodes = new[]
            {
                Node("rail2", LadderElementKind.PowerRailLeft),
                Node("na", LadderElementKind.NormallyClosedContact, "A"),
                Node("coil2", LadderElementKind.OutputCoil, "Y")
            },
            Connections = new[] { Conn("w3", "rail2", "na"), Conn("w4", "na", "coil2") }
        };

        var scenario = new VerificationScenario
        {
            ScenarioId = "net-order-001",
            CycleMs = 10,
            DurationMs = 20,
            InitialValues = new Dictionary<string, bool> { ["A"] = true }
        };

        var forward = LadderSimulator.Run(
            new LadderProgram { ProgramId = "MAIN", Networks = new[] { n1, n2 } }, scenario, BoolVars("A", "Y"));
        Assert.True(forward.Passed);
        Assert.False(forward.FinalValues["Y"]);

        var reversed = LadderSimulator.Run(
            new LadderProgram { ProgramId = "MAIN", Networks = new[] { n2, n1 } }, scenario, BoolVars("A", "Y"));
        Assert.True(reversed.Passed);
        Assert.True(reversed.FinalValues["Y"]);
    }

    [Fact]
    public void Rung_comment_and_right_rail_are_tolerated_without_changing_results()
    {
        var program = Program(Network("N1",
            Node("cmt", LadderElementKind.RungComment),
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("b", LadderElementKind.NormallyOpenContact, "B"),
            Node("coil", LadderElementKind.OutputCoil, "Y"),
            Node("rr", LadderElementKind.PowerRailRight)),
            Conn("w1", "rail", "a"), Conn("w2", "a", "b"), Conn("w3", "b", "coil"), Conn("w4", "coil", "rr"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "structural-001",
            CycleMs = 10,
            DurationMs = 20,
            InitialValues = new Dictionary<string, bool> { ["A"] = true, ["B"] = true },
            Assertions = new[] { new ScenarioAssertion { AtMs = 10, Variable = "Y", Expected = true } }
        }, BoolVars("A", "B", "Y"));

        Assert.True(result.Passed);
        Assert.DoesNotContain(result.Diagnostics, x => x.Code == "E_SIM_UNSUPPORTED_NODE");
        Assert.True(result.FinalValues["Y"]);
    }

    [Fact]
    public void Failed_assertion_records_actual_value_and_replay_completes()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "a"), Conn("w2", "a", "coil"));

        var scenario = new VerificationScenario
        {
            ScenarioId = "assert-fail-001",
            CycleMs = 10,
            DurationMs = 100,
            InitialValues = new Dictionary<string, bool> { ["A"] = false },
            Assertions = new[] { new ScenarioAssertion { AtMs = 50, Variable = "Y", Expected = true } }
        };

        var result = LadderSimulator.Run(program, scenario);

        Assert.False(result.Passed);
        Assert.Empty(result.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error));
        var outcome = Assert.Single(result.AssertionResults);
        Assert.False(outcome.Passed);
        Assert.True(outcome.Expected);
        Assert.False(outcome.Actual);
        Assert.Equal(50, outcome.EvaluatedAtMs);
        Assert.Equal(11, result.ScanCount);
        Assert.Equal(11, result.Trace.Count);
    }

    [Theory]
    [InlineData(LadderElementKind.CounterDown)]
    [InlineData(LadderElementKind.CounterUpDown)]
    [InlineData(LadderElementKind.Compare)]
    [InlineData(LadderElementKind.Move)]
    [InlineData(LadderElementKind.Arithmetic)]
    [InlineData(LadderElementKind.FunctionBlockCall)]
    [InlineData(LadderElementKind.VendorInstruction)]
    [InlineData(LadderElementKind.PositiveEdgeContact)]
    [InlineData(LadderElementKind.NegativeEdgeContact)]
    [InlineData(LadderElementKind.NegatedCoil)]
    public void Unsupported_nodes_are_rejected_not_approximated(LadderElementKind kind)
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("x", kind, "A"),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "x"), Conn("w2", "x", "coil"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "unsupported-001",
            CycleMs = 10,
            DurationMs = 50,
            InitialValues = new Dictionary<string, bool> { ["A"] = true }
        });

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, x => x.Code == "E_SIM_UNSUPPORTED_NODE" && x.Severity == DiagnosticSeverity.Error);
        Assert.Equal(0, result.ScanCount);
        Assert.Empty(result.Trace);
    }

    [Fact]
    public void Ton_waitsForPresetAtScanBoundaryThenDrivesItsVariableAndDownstreamCoil()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("start", LadderElementKind.NormallyOpenContact, "Start"),
            TimerOn("ton", "Done", 20),
            Node("coil", LadderElementKind.OutputCoil, "Run")),
            Conn("w1", "rail", "start"), Conn("w2", "start", "ton"), Conn("w3", "ton", "coil"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "ton-boundaries",
            CycleMs = 10,
            DurationMs = 20,
            InitialValues = new Dictionary<string, bool> { ["Start"] = true },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 0, Variable = "Done", Expected = false },
                new ScenarioAssertion { AtMs = 10, Variable = "Run", Expected = false },
                new ScenarioAssertion { AtMs = 20, Variable = "Done", Expected = true },
                new ScenarioAssertion { AtMs = 20, Variable = "Run", Expected = true }
            }
        }, BoolVars("Start", "Done", "Run"));

        Assert.True(result.Passed);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_UNSUPPORTED_NODE");
        Assert.Equal(new[] { false, false, true, true }, result.AssertionResults.Select(assertion => assertion.Actual));
    }

    [Fact]
    public void TonInputDropResetsElapsedTimeAndNextRisingInputStartsOver()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("start", LadderElementKind.NormallyOpenContact, "Start"),
            TimerOn("ton", "Done", 20)),
            Conn("w1", "rail", "start"), Conn("w2", "start", "ton"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "ton-reset",
            CycleMs = 10,
            DurationMs = 60,
            InitialValues = new Dictionary<string, bool> { ["Start"] = true },
            Steps = new[]
            {
                new ScenarioStep { AtMs = 30, SetInputs = new Dictionary<string, bool> { ["Start"] = false } },
                new ScenarioStep { AtMs = 40, SetInputs = new Dictionary<string, bool> { ["Start"] = true } }
            },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 20, Variable = "Done", Expected = true },
                new ScenarioAssertion { AtMs = 30, Variable = "Done", Expected = false },
                new ScenarioAssertion { AtMs = 50, Variable = "Done", Expected = false },
                new ScenarioAssertion { AtMs = 60, Variable = "Done", Expected = true }
            }
        }, BoolVars("Start", "Done"));

        Assert.True(result.Passed);
        Assert.Equal(new[] { true, false, false, true }, result.AssertionResults.Select(assertion => assertion.Actual));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("10ms")]
    public void TonRejectsMissingOrInvalidPreset(string? presetMs)
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            TimerOn("ton", "Done", presetMs)),
            Conn("w1", "rail", "ton"));

        var result = LadderSimulator.Run(program, new VerificationScenario { ScenarioId = "ton-invalid-preset", CycleMs = 10, DurationMs = 10 });

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TIMER_PRESET" && diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(0, result.ScanCount);
        Assert.Empty(result.Trace);
    }

    [Fact]
    public void TonRejectsUnmodeledParametersInsteadOfIgnoringThem()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            new LadderNode
            {
                Id = "ton",
                Kind = LadderElementKind.TimerOn,
                Variable = "Done",
                Parameters = new Dictionary<string, string> { ["presetMs"] = "20", ["vendorMode"] = "fast" }
            }),
            Conn("w1", "rail", "ton"));

        var result = LadderSimulator.Run(program, new VerificationScenario { ScenarioId = "ton-unknown-parameter", CycleMs = 10, DurationMs = 10 });

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TIMER_PARAMETER" && diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Equal(0, result.ScanCount);
    }

    [Fact]
    public void TofAssertsImmediatelyDelaysDropAndRestartsDelayOnReenergization()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("start", LadderElementKind.NormallyOpenContact, "Start"),
            TimerBlock("tof", LadderElementKind.TimerOff, "Done", 20),
            Node("coil", LadderElementKind.OutputCoil, "Run")),
            Conn("w1", "rail", "start"), TimerInputConn("w2", "start", "tof"),
            TimerOutputConn("w3", "tof", "coil"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "tof-boundaries-and-retrigger",
            CycleMs = 10,
            DurationMs = 60,
            InitialValues = new Dictionary<string, bool> { ["Start"] = true },
            Steps = new[]
            {
                new ScenarioStep { AtMs = 20, SetInputs = new Dictionary<string, bool> { ["Start"] = false } },
                new ScenarioStep { AtMs = 30, SetInputs = new Dictionary<string, bool> { ["Start"] = true } },
                new ScenarioStep { AtMs = 40, SetInputs = new Dictionary<string, bool> { ["Start"] = false } }
            },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 0, Variable = "Done", Expected = true },
                new ScenarioAssertion { AtMs = 20, Variable = "Run", Expected = true },
                new ScenarioAssertion { AtMs = 30, Variable = "Done", Expected = true },
                new ScenarioAssertion { AtMs = 50, Variable = "Run", Expected = true },
                new ScenarioAssertion { AtMs = 60, Variable = "Done", Expected = false }
            }
        }, BoolVars("Start", "Done", "Run"));

        Assert.True(result.Passed);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code.StartsWith("E_SIM_TIMER", StringComparison.Ordinal));
        Assert.Equal(new[] { true, true, true, true, false }, result.AssertionResults.Select(assertion => assertion.Actual));
    }

    [Fact]
    public void TpEmitsOnePulsePerSampledRisingEdgeAndDoesNotRetriggerWhileInputStaysHigh()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("start", LadderElementKind.NormallyOpenContact, "Start"),
            TimerBlock("tp", LadderElementKind.TimerPulse, "Pulse", 20)),
            Conn("w1", "rail", "start"), TimerInputConn("w2", "start", "tp"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "tp-rising-edge",
            CycleMs = 10,
            DurationMs = 70,
            Steps = new[]
            {
                new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["Start"] = true } },
                new ScenarioStep { AtMs = 40, SetInputs = new Dictionary<string, bool> { ["Start"] = false } },
                new ScenarioStep { AtMs = 50, SetInputs = new Dictionary<string, bool> { ["Start"] = true } }
            },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 10, Variable = "Pulse", Expected = true },
                new ScenarioAssertion { AtMs = 20, Variable = "Pulse", Expected = true },
                new ScenarioAssertion { AtMs = 30, Variable = "Pulse", Expected = false },
                new ScenarioAssertion { AtMs = 50, Variable = "Pulse", Expected = true },
                new ScenarioAssertion { AtMs = 70, Variable = "Pulse", Expected = false }
            }
        }, BoolVars("Start", "Pulse"));

        Assert.True(result.Passed);
        Assert.Equal(new[] { true, true, false, true, false }, result.AssertionResults.Select(assertion => assertion.Actual));
    }

    [Fact]
    public void TpIgnoresNewRisingEdgeWhilePulseIsActive()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("start", LadderElementKind.NormallyOpenContact, "Start"),
            TimerBlock("tp", LadderElementKind.TimerPulse, "Pulse", 30)),
            Conn("w1", "rail", "start"), TimerInputConn("w2", "start", "tp"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "tp-no-retrigger-during-active-pulse",
            CycleMs = 10,
            DurationMs = 40,
            InitialValues = new Dictionary<string, bool> { ["Start"] = true },
            Steps = new[]
            {
                new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["Start"] = false } },
                new ScenarioStep { AtMs = 20, SetInputs = new Dictionary<string, bool> { ["Start"] = true } },
                new ScenarioStep { AtMs = 30, SetInputs = new Dictionary<string, bool> { ["Start"] = false } }
            },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 0, Variable = "Pulse", Expected = true },
                new ScenarioAssertion { AtMs = 20, Variable = "Pulse", Expected = true },
                new ScenarioAssertion { AtMs = 30, Variable = "Pulse", Expected = false },
                new ScenarioAssertion { AtMs = 40, Variable = "Pulse", Expected = false }
            }
        }, BoolVars("Start", "Pulse"));

        Assert.True(result.Passed);
        Assert.Equal(new[] { true, true, false, false }, result.AssertionResults.Select(assertion => assertion.Actual));
    }

    [Theory]
    [InlineData(LadderElementKind.TimerOff)]
    [InlineData(LadderElementKind.TimerPulse)]
    public void TofAndTpRejectElapsedTimePinsAndMalformedDirections(LadderElementKind kind)
    {
        var timer = TimerBlock("timer", kind, "Q", 10);
        var elapsedTimePort = new LadderNode
        {
            Id = timer.Id,
            Kind = timer.Kind,
            Variable = timer.Variable,
            Parameters = timer.Parameters,
            Ports = timer.Ports.Append(new LadderPort("ET", "out")).ToArray()
        };
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            elapsedTimePort),
            TimerInputConn("w1", "rail", "timer"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "timer-et-unsupported",
            CycleMs = 10,
            DurationMs = 20
        });

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TIMER_PORTS");
        Assert.Equal(0, result.ScanCount);

        var badDirectionProgram = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            TimerBlock("timer", kind, "Q", 10, outputDirection: "in")),
            TimerInputConn("w1", "rail", "timer"));
        var badDirectionResult = LadderSimulator.Run(badDirectionProgram, new VerificationScenario
        {
            ScenarioId = "timer-wrong-direction",
            CycleMs = 10,
            DurationMs = 20
        });
        Assert.False(badDirectionResult.Passed);
        Assert.Contains(badDirectionResult.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TIMER_PORT_DIRECTION");
        Assert.Equal(0, badDirectionResult.ScanCount);

    }

    [Fact]
    public void Timer_requires_input_and_rejects_non_boolean_preset_shapes()
    {
        var missingInput = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            TimerBlock("tof", LadderElementKind.TimerOff, "Done", 10)));
        var missingInputResult = LadderSimulator.Run(missingInput, new VerificationScenario
        {
            ScenarioId = "tof-no-input",
            CycleMs = 10,
            DurationMs = 10
        });
        Assert.False(missingInputResult.Passed);
        Assert.Contains(missingInputResult.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TIMER_INPUT_REQUIRED");

        var badPreset = TimerBlock("tp", LadderElementKind.TimerPulse, "Pulse", -1);
        var badPresetProgram = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft), badPreset),
            TimerInputConn("w1", "rail", "tp"));
        var badPresetResult = LadderSimulator.Run(badPresetProgram, new VerificationScenario
        {
            ScenarioId = "tp-negative-preset",
            CycleMs = 10,
            DurationMs = 10
        });
        Assert.False(badPresetResult.Passed);
        Assert.Contains(badPresetResult.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_TIMER_PRESET");
        Assert.Equal(0, badPresetResult.ScanCount);
    }

    [Fact]
    public void CtuCountsOnlyRisingCuEdgesAndQTurnsOnAtPvWhileCuRemainsHigh()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("cu", LadderElementKind.NormallyOpenContact, "CountPulse"),
            CounterUp("ctu", "Reached", 2)),
            Conn("w1", "rail", "cu"), CtuInputConn("w2", "cu", "ctu", "CU"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "ctu-rising-edges",
            CycleMs = 10,
            DurationMs = 50,
            InitialValues = new Dictionary<string, bool> { ["CountPulse"] = false },
            Steps = new[]
            {
                new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["CountPulse"] = true } },
                new ScenarioStep { AtMs = 20, SetInputs = new Dictionary<string, bool> { ["CountPulse"] = false } },
                new ScenarioStep { AtMs = 30, SetInputs = new Dictionary<string, bool> { ["CountPulse"] = true } }
            },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 10, Variable = "Reached", Expected = false },
                new ScenarioAssertion { AtMs = 30, Variable = "Reached", Expected = true },
                new ScenarioAssertion { AtMs = 50, Variable = "Reached", Expected = true }
            }
        }, BoolVars("CountPulse", "Reached"));

        Assert.True(result.Passed);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code.StartsWith("E_SIM_CTU", StringComparison.Ordinal));
        Assert.Equal(new[] { false, true, true }, result.AssertionResults.Select(assertion => assertion.Actual));
    }

    [Fact]
    public void CtuResetDominatesCuAndClearsTheAccumulatedCount()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("cu", LadderElementKind.NormallyOpenContact, "CountPulse"),
            Node("reset", LadderElementKind.NormallyOpenContact, "Reset"),
            CounterUp("ctu", "Reached", 2)),
            Conn("w1", "rail", "cu"), Conn("w2", "rail", "reset"),
            CtuInputConn("w3", "cu", "ctu", "CU"), CtuInputConn("w4", "reset", "ctu", "R"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "ctu-reset-priority",
            CycleMs = 10,
            DurationMs = 100,
            InitialValues = new Dictionary<string, bool> { ["CountPulse"] = false, ["Reset"] = false },
            Steps = new[]
            {
                new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["CountPulse"] = true } },
                new ScenarioStep { AtMs = 20, SetInputs = new Dictionary<string, bool> { ["CountPulse"] = false } },
                new ScenarioStep { AtMs = 30, SetInputs = new Dictionary<string, bool> { ["CountPulse"] = true } },
                new ScenarioStep { AtMs = 50, SetInputs = new Dictionary<string, bool> { ["Reset"] = true } },
                new ScenarioStep { AtMs = 60, SetInputs = new Dictionary<string, bool> { ["Reset"] = false } },
                new ScenarioStep { AtMs = 70, SetInputs = new Dictionary<string, bool> { ["CountPulse"] = false } },
                new ScenarioStep { AtMs = 80, SetInputs = new Dictionary<string, bool> { ["CountPulse"] = true } },
                new ScenarioStep { AtMs = 90, SetInputs = new Dictionary<string, bool> { ["CountPulse"] = false } },
                new ScenarioStep { AtMs = 100, SetInputs = new Dictionary<string, bool> { ["CountPulse"] = true } }
            },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 30, Variable = "Reached", Expected = true },
                new ScenarioAssertion { AtMs = 50, Variable = "Reached", Expected = false },
                new ScenarioAssertion { AtMs = 60, Variable = "Reached", Expected = false },
                new ScenarioAssertion { AtMs = 80, Variable = "Reached", Expected = false },
                new ScenarioAssertion { AtMs = 100, Variable = "Reached", Expected = true }
            }
        }, BoolVars("CountPulse", "Reset", "Reached"));

        Assert.True(result.Passed);
        Assert.Equal(new[] { true, false, false, false, true }, result.AssertionResults.Select(assertion => assertion.Actual));
    }

    [Fact]
    public void CtuZeroPresetMakesQTrueAtFirstScanWithoutAcuEdge()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            CounterUp("ctu", "Reached", 0)),
            CtuInputConn("w1", "rail", "ctu", "CU"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "ctu-zero-preset",
            CycleMs = 10,
            DurationMs = 0,
            Assertions = new[] { new ScenarioAssertion { AtMs = 0, Variable = "Reached", Expected = true } }
        }, BoolVars("Reached"));

        Assert.True(result.Passed);
        Assert.Single(result.Trace);
        Assert.True(result.Trace[0].Values["Reached"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("two")]
    public void CtuRejectsMissingOrInvalidPreset(string? preset)
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            CounterUp("ctu", "Reached", preset)),
            CtuInputConn("w1", "rail", "ctu", "CU"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "ctu-invalid-pv",
            CycleMs = 10,
            DurationMs = 10
        });

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_CTU_PRESET");
        Assert.Equal(0, result.ScanCount);
    }

    [Fact]
    public void CtuRejectsMalformedPortDirectionAndDuplicateCuConnections()
    {
        var badDirection = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            CounterUp("ctu", "Reached", 2, cuDirection: "out")),
            CtuInputConn("w1", "rail", "ctu", "CU"));
        var badDirectionResult = LadderSimulator.Run(badDirection, new VerificationScenario
        {
            ScenarioId = "ctu-bad-direction",
            CycleMs = 10,
            DurationMs = 10
        });

        Assert.False(badDirectionResult.Passed);
        Assert.Contains(badDirectionResult.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_CTU_PORT_DIRECTION");
        Assert.Equal(0, badDirectionResult.ScanCount);

        var duplicateCu = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("source1", LadderElementKind.NormallyOpenContact, "A"),
            Node("source2", LadderElementKind.NormallyOpenContact, "B"),
            CounterUp("ctu", "Reached", 2)),
            Conn("w1", "rail", "source1"), Conn("w2", "rail", "source2"),
            CtuInputConn("w3", "source1", "ctu", "CU"), CtuInputConn("w4", "source2", "ctu", "CU"));
        var duplicateCuResult = LadderSimulator.Run(duplicateCu, new VerificationScenario
        {
            ScenarioId = "ctu-duplicate-cu",
            CycleMs = 10,
            DurationMs = 10,
            InitialValues = new Dictionary<string, bool> { ["A"] = false, ["B"] = true }
        });

        Assert.False(duplicateCuResult.Passed);
        Assert.Contains(duplicateCuResult.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_CTU_INPUT_FANIN");
        Assert.Equal(0, duplicateCuResult.ScanCount);
    }

    [Fact]
    public void CtuRejectsCvWiringBecauseNumericCounterValueIsOutsideBooleanSimulation()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            CounterUp("ctu", "Reached", 2),
            Node("coil", LadderElementKind.OutputCoil, "Run")),
            CtuInputConn("w1", "rail", "ctu", "CU"),
            new LadderConnection("w2", "ctu", "CV", "coil", "in"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "ctu-cv-unsupported",
            CycleMs = 10,
            DurationMs = 10
        });

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_SIM_CTU_CV_UNSUPPORTED");
        Assert.Equal(0, result.ScanCount);
    }

    [Fact]
    public void Connection_to_unknown_node_is_rejected()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "ghost"), Conn("w2", "ghost", "coil"));

        var result = LadderSimulator.Run(program, new VerificationScenario { ScenarioId = "bad-ref-001", DurationMs = 20 });

        Assert.False(result.Passed);
        Assert.Equal(2, result.Diagnostics.Count(x => x.Code == "E_SIM_UNKNOWN_NODE"));
        Assert.Equal(0, result.ScanCount);
    }

    [Fact]
    public void Contact_variable_without_provider_is_rejected()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("a", LadderElementKind.NormallyOpenContact, "Phantom"),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "a"), Conn("w2", "a", "coil"));

        var result = LadderSimulator.Run(program, new VerificationScenario { ScenarioId = "bad-ref-002", DurationMs = 20 });

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, x => x.Code == "E_SIM_UNKNOWN_VARIABLE" && x.Message.Contains("Phantom"));
        Assert.Equal(0, result.ScanCount);
    }

    [Fact]
    public void Assertion_for_unknown_variable_is_rejected()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "coil"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "bad-ref-003",
            DurationMs = 20,
            Assertions = new[] { new ScenarioAssertion { AtMs = 10, Variable = "NotThere", Expected = true } }
        });

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, x => x.Code == "E_SIM_UNKNOWN_VARIABLE" && x.Message.Contains("NotThere"));
        Assert.Equal(0, result.ScanCount);
        Assert.Empty(result.Trace);
    }

    [Fact]
    public void Step_conflicting_with_coil_driver_is_rejected()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "a"), Conn("w2", "a", "coil"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "step-conflict-001",
            DurationMs = 30,
            InitialValues = new Dictionary<string, bool> { ["A"] = false },
            Steps = new[] { new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["Y"] = true } } }
        });

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, x => x.Code == "E_SIM_STEP_DRIVER_CONFLICT");
        Assert.Equal(0, result.ScanCount);
    }

    [Fact]
    public void Wire_cycle_is_rejected_instead_of_guessing_a_fixpoint()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("b", LadderElementKind.NormallyOpenContact, "B"),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "a"), Conn("w2", "a", "b"), Conn("w3", "b", "a"), Conn("w4", "b", "coil"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "cycle-001",
            DurationMs = 20,
            InitialValues = new Dictionary<string, bool> { ["A"] = true, ["B"] = true }
        });

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, x => x.Code == "E_SIM_CYCLE");
        Assert.Equal(0, result.ScanCount);
    }

    [Fact]
    public void Nonpositive_cycle_and_negative_times_are_rejected()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "coil"));

        var zeroCycle = LadderSimulator.Run(program, new VerificationScenario { ScenarioId = "bad-time-001", CycleMs = 0 });
        Assert.False(zeroCycle.Passed);
        Assert.Contains(zeroCycle.Diagnostics, x => x.Code == "E_SIM_INVALID_TIMING");

        var negativeStep = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "bad-time-002",
            CycleMs = 10,
            DurationMs = 10,
            Steps = new[] { new ScenarioStep { AtMs = -5, SetInputs = new Dictionary<string, bool> { ["Y"] = true } } }
        });
        Assert.Contains(negativeStep.Diagnostics, x => x.Code == "E_SIM_INVALID_TIMING");
    }

    [Fact]
    public void Scan_trace_and_event_budgets_reject_oversized_runs()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "coil"));

        var tooManyScans = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "budget-001",
            CycleMs = 10,
            DurationMs = 5_000_000
        });
        Assert.Contains(tooManyScans.Diagnostics, x => x.Code == "E_SIM_SCAN_BUDGET");
        Assert.Equal(0, tooManyScans.ScanCount);

        var tooManySamples = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "budget-002",
            CycleMs = 10,
            DurationMs = 200,
            MaxTraceSamples = 5
        });
        Assert.Contains(tooManySamples.Diagnostics, x => x.Code == "E_SIM_TRACE_BUDGET");

        var tooManyEvents = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "budget-003",
            CycleMs = 10,
            DurationMs = 30,
            MaxScenarioEvents = 1,
            Steps = new[]
            {
                new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["Extra"] = true } },
                new ScenarioStep { AtMs = 20, SetInputs = new Dictionary<string, bool> { ["Extra"] = false } }
            }
        });
        Assert.Contains(tooManyEvents.Diagnostics, x => x.Code == "E_SIM_EVENT_BUDGET");
    }

    [Fact]
    public void Trace_sampling_respects_trace_every_period_and_content()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "a"), Conn("w2", "a", "coil"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "trace-001",
            CycleMs = 10,
            DurationMs = 100,
            TraceEveryMs = 25,
            InitialValues = new Dictionary<string, bool> { ["A"] = false },
            Steps = new[] { new ScenarioStep { AtMs = 10, SetInputs = new Dictionary<string, bool> { ["A"] = true } } }
        }, BoolVars("A", "Y"));

        Assert.True(result.Passed);
        Assert.Equal(3, result.Trace.Count);
        Assert.Equal(new[] { 0, 50, 100 }, result.Trace.Select(x => x.TimeMs).ToArray());
        Assert.False(result.Trace[0].Values["Y"]);
        Assert.True(result.Trace[1].Values["Y"]);
        Assert.True(result.Trace[2].Values["Y"]);
        Assert.Equal(new[] { "A", "Y" }, result.Trace[0].Values.Keys.ToArray());
    }

    [Fact]
    public void Declared_non_bool_operand_is_rejected()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("a", LadderElementKind.NormallyOpenContact, "Word"),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "a"), Conn("w2", "a", "coil"));

        var result = LadderSimulator.Run(program, new VerificationScenario { ScenarioId = "type-001", DurationMs = 20 },
            new[]
            {
                new EngineeringVariable { Symbol = "Word", DataType = PlcDataType.Int16 },
                new EngineeringVariable { Symbol = "Y", DataType = PlcDataType.Bool }
            });

        Assert.False(result.Passed);
        Assert.Contains(result.Diagnostics, x => x.Code == "E_SIM_TYPE_MISMATCH");
    }

    [Fact]
    public void Scenario_without_events_still_runs_one_scan()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "a"), Conn("w2", "a", "coil"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "zero-event",
            InitialValues = new Dictionary<string, bool> { ["A"] = true }
        });

        Assert.True(result.Passed);
        Assert.Equal(1, result.ScanCount);
        Assert.Single(result.Trace);
        Assert.True(result.FinalValues["Y"]);
    }

    [Fact]
    public void Step_and_assertion_on_the_same_boundary_use_the_post_scan_value()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("a", LadderElementKind.NormallyOpenContact, "A"),
            Node("coil", LadderElementKind.OutputCoil, "Y")),
            Conn("w1", "rail", "a"), Conn("w2", "a", "coil"));

        var result = LadderSimulator.Run(program, new VerificationScenario
        {
            ScenarioId = "boundary-001",
            CycleMs = 10,
            DurationMs = 100,
            InitialValues = new Dictionary<string, bool> { ["A"] = false },
            Steps = new[] { new ScenarioStep { AtMs = 100, SetInputs = new Dictionary<string, bool> { ["A"] = true } } },
            Assertions = new[]
            {
                new ScenarioAssertion { AtMs = 90, Variable = "Y", Expected = false },
                new ScenarioAssertion { AtMs = 100, Variable = "Y", Expected = true }
            }
        });

        Assert.True(result.Passed);
        Assert.Equal(new[] { 90, 100 }, result.AssertionResults.Select(x => x.EvaluatedAtMs).ToArray());
    }

    [Fact]
    public void Replay_is_repeatable_and_survives_json_round_trip()
    {
        var program = Program(Network("N1",
            Node("rail", LadderElementKind.PowerRailLeft),
            Node("estop", LadderElementKind.NormallyClosedContact, "EStop"),
            Node("start", LadderElementKind.NormallyOpenContact, "StartButton"),
            Node("latch", LadderElementKind.NormallyOpenContact, "ConveyorRun"),
            Node("coil", LadderElementKind.OutputCoil, "ConveyorRun")),
            Conn("w1", "rail", "estop"), Conn("w2", "estop", "start"), Conn("w3", "estop", "latch"),
            Conn("w4", "start", "coil"), Conn("w5", "latch", "coil"));

        var scenario = new VerificationScenario
        {
            ScenarioId = "replay-001",
            CycleMs = 10,
            DurationMs = 200,
            InitialValues = new Dictionary<string, bool> { ["EStop"] = false, ["StartButton"] = false },
            Steps = new[] { new ScenarioStep { AtMs = 50, SetInputs = new Dictionary<string, bool> { ["StartButton"] = true } } },
            Assertions = new[] { new ScenarioAssertion { AtMs = 150, Variable = "ConveyorRun", Expected = true } }
        };

        var first = LadderSimulator.Run(program, scenario, BoolVars("EStop", "StartButton", "ConveyorRun"));
        var second = LadderSimulator.Run(program, scenario, BoolVars("EStop", "StartButton", "ConveyorRun"));

        Assert.True(first.Passed);
        Assert.Equal(first.TraceHash, second.TraceHash);
        Assert.Equal(first.ProgramHash, second.ProgramHash);
        Assert.Equal(first.ScenarioHash, second.ScenarioHash);
        Assert.Equal(EngineeringJson.Serialize(first.Trace), EngineeringJson.Serialize(second.Trace));
        Assert.Equal(
            first.AssertionResults.Select(x => (x.Variable, x.Expected, x.Actual, x.EvaluatedAtMs, x.Passed)),
            second.AssertionResults.Select(x => (x.Variable, x.Expected, x.Actual, x.EvaluatedAtMs, x.Passed)));

        var reloadedProgram = EngineeringJson.Deserialize<LadderProgram>(EngineeringJson.Serialize(program))!;
        var reloadedScenario = EngineeringJson.Deserialize<VerificationScenario>(EngineeringJson.Serialize(scenario))!;
        var third = LadderSimulator.Run(reloadedProgram, reloadedScenario, BoolVars("EStop", "StartButton", "ConveyorRun"));

        Assert.NotNull(reloadedProgram);
        Assert.NotNull(reloadedScenario);
        Assert.True(third.Passed);
        Assert.Equal(first.TraceHash, third.TraceHash);
        Assert.Equal(first.ProgramHash, third.ProgramHash);
        Assert.Equal(first.ScanCount, third.ScanCount);
    }

    private static LadderNode Node(string id, LadderElementKind kind, string? variable = null)
        => new() { Id = id, Kind = kind, Variable = variable };

    private static LadderNode TimerOn(string id, string variable, int presetMs)
        => TimerOn(id, variable, presetMs.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static LadderNode TimerOn(string id, string variable, string? presetMs)
        => new()
        {
            Id = id,
            Kind = LadderElementKind.TimerOn,
            Variable = variable,
            Parameters = presetMs is null
                ? new Dictionary<string, string>()
                : new Dictionary<string, string> { ["presetMs"] = presetMs }
        };

    private static LadderNode TimerBlock(
        string id,
        LadderElementKind kind,
        string variable,
        int presetMs,
        string inputDirection = "in",
        string outputDirection = "out")
        => new()
        {
            Id = id,
            Kind = kind,
            Variable = variable,
            Parameters = new Dictionary<string, string>
            {
                ["presetMs"] = presetMs.ToString(System.Globalization.CultureInfo.InvariantCulture)
            },
            Ports = new[]
            {
                new LadderPort("IN", inputDirection),
                new LadderPort("Q", outputDirection)
            }
        };

    private static LadderNode CounterUp(string id, string qVariable, int preset, string cuDirection = "in")
        => CounterUp(id, qVariable, preset.ToString(System.Globalization.CultureInfo.InvariantCulture), cuDirection);

    private static LadderNode CounterUp(string id, string qVariable, string? preset, string cuDirection = "in")
        => new()
        {
            Id = id,
            Kind = LadderElementKind.CounterUp,
            Variable = qVariable,
            Parameters = preset is null
                ? new Dictionary<string, string>()
                : new Dictionary<string, string> { ["PV"] = preset },
            Ports = new[]
            {
                new LadderPort("CU", cuDirection),
                new LadderPort("R", "in"),
                new LadderPort("Q", "out"),
                new LadderPort("CV", "out")
            }
        };

    private static LadderConnection Conn(string id, string source, string target)
        => new(id, source, "out", target, "in");

    private static LadderConnection CtuInputConn(string id, string source, string target, string inputPin)
        => new(id, source, "out", target, inputPin);

    private static LadderConnection TimerInputConn(string id, string source, string target)
        => new(id, source, "out", target, "IN");

    private static LadderConnection TimerOutputConn(string id, string source, string target)
        => new(id, source, "Q", target, "in");

    private static LadderNetwork Network(string id, params LadderNode[] nodes)
        => new() { Id = id, Nodes = nodes };

    private static LadderProgram Program(LadderNetwork network, params LadderConnection[] connections)
        => new()
        {
            ProgramId = "MAIN",
            Networks = new[] { new LadderNetwork { Id = network.Id, Nodes = network.Nodes, Connections = connections } }
        };

    private static EngineeringVariable[] BoolVars(params string[] symbols)
        => symbols.Select(s => new EngineeringVariable { Symbol = s, DataType = PlcDataType.Bool }).ToArray();
}
