using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Scenarios;
using PlcMcp.Engineering.Ladder.Simulation;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Tests.Integration;

/// <summary>
/// W27 integration checks for the Level-1 simulator (<see cref="ILadderSimulator"/>) driven through
/// <see cref="LadderScenarioRunner"/> — the pair that turns a <see cref="VerificationScenario"/> into pass/fail evidence.
/// <para>
/// Programs are built by hand from the Wave-0 IR contracts (no IDE, no PLC, no vendor toolchain), so a drift in the
/// documented scan semantics fails here: TON/TOF/TP, counters, instance members, rung scan order, <see cref="ILadderSimulator.Reset"/>,
/// <see cref="ScenarioStep.SettleScans"/>, invalid scenario inputs and cancellation of a run.
/// </para>
/// </summary>
public class SimulationScenarioIntegrationTests
{
    private static readonly ILadderSimulatorFactory Factory = LadderSimulatorFactory.Instance;

    // ---- Fixtures --------------------------------------------------------------------------------------------

    private static LadderProgram ProgramOf(params LadderNetwork[] networks) => new("P-W27", "W27 simulation integration", networks);

    private static LadderNetwork Network(string id, LadderElement[] elements, params LadderConnection[] connections)
        => new(id, null, null, elements, connections, []);

    private static LadderConnection Wire(string from, string to) => new(from, LadderElement.OutPort, to, LadderElement.InPort);

    private static VariableDefinition Bool(string name, string? initialValue = null)
        => new() { Name = name, DataType = "BOOL", Kind = VariableKind.Internal, InitialValue = initialValue };

    private static VariableDefinition Instance(string name, string dataType)
        => new() { Name = name, DataType = dataType, Kind = VariableKind.Instance };

    private static EngineeringProject ProjectOf(IReadOnlyList<VariableDefinition> variables) => new()
    {
        ProjectId = "PRJ-W27",
        Title = "W27 simulation integration",
        Variables = variables
    };

    private static readonly VariableDefinition[] TimerVariables =
    [
        Bool("Start"),
        Instance("Ton1", "TON"),
        Instance("Tof1", "TOF"),
        Instance("Tp1", "TP")
    ];

    /// <summary>Three timers fed from the same start contact, so one scenario can observe TON, TOF and TP per scan.</summary>
    private static LadderProgram TimerProgram() => ProgramOf(
        Network(
            "N1",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new TimerOn { Id = "T1", Instance = "Ton1", Preset = "T#30ms" },
                PowerRailRight.Create()
            ],
            Wire(LadderNetwork.LeftRailId, "C1"),
            Wire("C1", "T1")),
        Network(
            "N2",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C2", Variable = "Start" },
                new TimerOff { Id = "T2", Instance = "Tof1", Preset = "T#20ms" },
                PowerRailRight.Create()
            ],
            Wire(LadderNetwork.LeftRailId, "C2"),
            Wire("C2", "T2")),
        Network(
            "N3",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C3", Variable = "Start" },
                new TimerPulse { Id = "T3", Instance = "Tp1", Preset = "T#20ms" },
                PowerRailRight.Create()
            ],
            Wire(LadderNetwork.LeftRailId, "C3"),
            Wire("C3", "T3")));

    /// <summary>Classic start/stop station with seal-in: Start (NO) parallel to Run (NO), both in series with Stop (NC).</summary>
    private static LadderProgram SealInProgram() => ProgramOf(Network(
        "N1",
        [
            PowerRailLeft.Create(),
            new NormallyOpenContact { Id = "C1", Variable = "Start" },
            new NormallyOpenContact { Id = "C2", Variable = "Run" },
            new NormallyClosedContact { Id = "C3", Variable = "Stop" },
            new OutputCoil { Id = "K1", Variable = "Run" },
            PowerRailRight.Create()
        ],
        Wire(LadderNetwork.LeftRailId, "C1"),
        Wire(LadderNetwork.LeftRailId, "C2"),
        Wire("C1", "C3"),
        Wire("C2", "C3"),
        Wire("C3", "K1")));

    private static void Set(ILadderSimulator simulator, string variable, bool value)
        => Assert.True(simulator.TrySetInput(variable, LadderValue.Of(value)), $"'{variable}' must be a writable input");

    private static ScenarioAssertion IsTrue(string variable)
        => new() { Variable = variable, Operator = AssertionOperator.IsTrue };

    private static ScenarioAssertion IsFalse(string variable)
        => new() { Variable = variable, Operator = AssertionOperator.IsFalse };

    private static ScenarioAssertion EqualsValue(string variable, string expected)
        => new() { Variable = variable, Operator = AssertionOperator.Equals, Expected = expected };

    // ---- TON / TOF / TP --------------------------------------------------------------------------------------

    [Fact]
    public void TimerBlocks_FollowTheirDocumentedLifecycleAcrossScenarioSteps()
    {
        var simulator = Factory.Create(TimerProgram(), TimerVariables, 10);
        var runner = new LadderScenarioRunner(simulator, ProjectOf(TimerVariables));

        var scenario = new VerificationScenario
        {
            Id = "SC-TIMERS",
            Title = "TON, TOF and TP over eight scans",
            Steps =
            [
                new ScenarioStep
                {
                    Comment = "start pressed: TON counts, TOF/TP are energised",
                    SetInputs = new Dictionary<string, string> { ["Start"] = "true" },
                    SettleScans = 1,
                    Assertions =
                    [
                        IsFalse("Ton1.Q"), EqualsValue("Ton1.ET", "T#10ms"),
                        IsTrue("Tof1.Q"), EqualsValue("Tof1.ET", "T#0ms"),
                        IsTrue("Tp1.Q"), EqualsValue("Tp1.ET", "T#0ms")
                    ]
                },
                new ScenarioStep
                {
                    Comment = "two more scans: TON reaches PT, TP expires",
                    SettleScans = 2,
                    Assertions =
                    [
                        IsTrue("Ton1.Q"), EqualsValue("Ton1.ET", "T#30ms"),
                        IsTrue("Tof1.Q"), EqualsValue("Tof1.ET", "T#0ms"),
                        IsFalse("Tp1.Q"), EqualsValue("Tp1.ET", "T#20ms")
                    ]
                },
                new ScenarioStep
                {
                    Comment = "start released: TON resets, TOF starts timing",
                    SetInputs = new Dictionary<string, string> { ["Start"] = "false" },
                    SettleScans = 1,
                    Assertions =
                    [
                        IsFalse("Ton1.Q"), EqualsValue("Ton1.ET", "T#0ms"),
                        IsTrue("Tof1.Q"), EqualsValue("Tof1.ET", "T#10ms"),
                        IsFalse("Tp1.Q")
                    ]
                },
                new ScenarioStep
                {
                    Comment = "TOF reaches its preset and drops",
                    SettleScans = 1,
                    Assertions = [IsFalse("Tof1.Q"), EqualsValue("Tof1.ET", "T#20ms")]
                },
                new ScenarioStep
                {
                    Comment = "TOF holds its elapsed time while the input stays low",
                    SettleScans = 1,
                    Assertions = [IsFalse("Tof1.Q"), EqualsValue("Tof1.ET", "T#20ms")]
                }
            ]
        };

        var result = runner.Run(scenario);

        Assert.True(result.Passed, string.Join(" | ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Empty(result.FailedAssertions);
        Assert.Equal(6, result.TotalScans);
    }

    [Fact]
    public void TimerOff_ThatWasNeverEnergised_StaysFalseAndDoesNotTime()
    {
        var program = ProgramOf(Network(
            "N1",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Enable" },
                new TimerOff { Id = "T2", Instance = "Tof1", Preset = "T#30ms" },
                PowerRailRight.Create()
            ],
            Wire(LadderNetwork.LeftRailId, "C1"),
            Wire("C1", "T2")));

        var simulator = Factory.Create(program, [Bool("Enable"), Instance("Tof1", "TOF")], 10);

        var scan = simulator.StepScan();

        Assert.Empty(scan.Diagnostics);
        // Q follows IN: an input that was never TRUE cannot start an off-delay, so Q must stay FALSE and ET at zero.
        Assert.False(simulator.Read("Tof1.Q").BoolValue);
        Assert.Equal(TimeSpan.Zero, simulator.Read("Tof1.ET").TimeValue);
    }

    // ---- Counters --------------------------------------------------------------------------------------------

    [Fact]
    public void CounterUp_WithoutResetInput_CountsRisingEdges()
    {
        // Reset is optional in the IR (CounterUp.Reset is nullable): omitting it must not reset on every scan.
        var program = ProgramOf(
            Network(
                "N1",
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C1", Variable = "Pulse" },
                    new CounterUp { Id = "CN1", Instance = "Cnt1", Preset = "2" },
                    PowerRailRight.Create()
                ],
                Wire(LadderNetwork.LeftRailId, "C1"),
                Wire("C1", "CN1")),
            Network(
                "N2",
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C2", Variable = "Cnt1.Q" },
                    new OutputCoil { Id = "K1", Variable = "Done" },
                    PowerRailRight.Create()
                ],
                Wire(LadderNetwork.LeftRailId, "C2"),
                Wire("C2", "K1")));

        var simulator = Factory.Create(program, [Bool("Pulse"), Bool("Done"), Instance("Cnt1", "CTU")], 10);

        simulator.StepScan();
        Assert.Equal(0, simulator.Read("Cnt1.CV").IntValue);

        Set(simulator, "Pulse", true);
        simulator.StepScan();
        Assert.Equal(1, simulator.Read("Cnt1.CV").IntValue);
        Assert.False(simulator.Read("Cnt1.Q").BoolValue);

        Set(simulator, "Pulse", false);
        simulator.StepScan();
        Set(simulator, "Pulse", true);
        simulator.StepScan();

        Assert.Equal(2, simulator.Read("Cnt1.CV").IntValue);
        Assert.True(simulator.Read("Cnt1.Q").BoolValue);
        Assert.True(simulator.Read("Done").BoolValue);
    }

    [Fact]
    public void CounterUpDown_WithoutOptionalInputs_CountsUpOnly()
    {
        // CountDown / Reset / Load are all optional: omitted inputs are FALSE, so only CU edges change CV.
        var program = ProgramOf(Network(
            "N1",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Up" },
                new CounterUpDown { Id = "CN3", Instance = "Cnt3", Preset = "2" },
                PowerRailRight.Create()
            ],
            Wire(LadderNetwork.LeftRailId, "C1"),
            Wire("C1", "CN3")));

        var simulator = Factory.Create(program, [Bool("Up"), Instance("Cnt3", "CTUD")], 10);

        simulator.StepScan();
        Assert.Equal(0, simulator.Read("Cnt3.CV").IntValue);
        Assert.True(simulator.Read("Cnt3.QD").BoolValue);

        Set(simulator, "Up", true);
        simulator.StepScan();
        Assert.Equal(1, simulator.Read("Cnt3.CV").IntValue);
        Assert.False(simulator.Read("Cnt3.QU").BoolValue);
        Assert.False(simulator.Read("Cnt3.QD").BoolValue);

        Set(simulator, "Up", false);
        simulator.StepScan();

        Set(simulator, "Up", true);
        simulator.StepScan();
        Assert.Equal(2, simulator.Read("Cnt3.CV").IntValue);
        Assert.True(simulator.Read("Cnt3.QU").BoolValue);
    }

    // ---- Instance members and the input/output split ---------------------------------------------------------

    [Fact]
    public void InstanceMembers_AreSnapshotButReadOnlyToScenarios()
    {
        var simulator = Factory.Create(TimerProgram(), TimerVariables, 10);
        simulator.StepScan();

        var snapshot = simulator.Snapshot();
        Assert.True(snapshot.ContainsKey("Ton1.Q"));
        Assert.True(snapshot.ContainsKey("Ton1.ET"));
        Assert.True(snapshot.ContainsKey("Tof1.ET"));
        Assert.False(snapshot.ContainsKey("Ton1"));           // the instance root has no scalar value
        Assert.True(simulator.Read("Ton1").IsUnknown);

        Assert.Equal(new[] { "Start" }, simulator.Inputs);
        Assert.Contains("Ton1.Q", simulator.Outputs);
        Assert.Contains("Ton1.ET", simulator.Outputs);
        Assert.Contains("Tp1.Q", simulator.Outputs);

        Assert.False(simulator.TrySetInput("Ton1.Q", "true"));                       // composite member
        Assert.False(simulator.TrySetInput("Ton1.ET", LadderValue.Of(TimeSpan.Zero))); // composite member
        Assert.False(simulator.TrySetInput("Ton1", "true"));                         // instance root
    }

    [Fact]
    public void ElementDrivenTag_IsRejectedAsScenarioInput()
    {
        var variables = new VariableDefinition[] { Bool("Start"), Bool("Stop"), Bool("Run") };
        var simulator = Factory.Create(SealInProgram(), variables, 10);

        // Run is written by a coil, so it is an output — never a scenario input.
        Assert.Equal(new[] { "Start", "Stop" }, simulator.Inputs);
        Assert.Equal(new[] { "Run" }, simulator.Outputs);
        Assert.False(simulator.TrySetInput("Run", "true"));
        Assert.False(simulator.TrySetInput("Run", LadderValue.Of(true)));

        simulator.StepScan();
        Assert.False(simulator.Read("Run").BoolValue);

        var runner = new LadderScenarioRunner(simulator, ProjectOf(variables));
        var scenario = new VerificationScenario
        {
            Id = "SC-OUTPUT-WRITE",
            Title = "a scenario must not drive a coil",
            Steps =
            [
                new ScenarioStep
                {
                    Comment = "write to the coil target",
                    SetInputs = new Dictionary<string, string> { ["Run"] = "true" }
                }
            ]
        };

        var result = runner.Run(scenario);

        var step = Assert.Single(result.Steps);
        Assert.False(step.Passed);
        Assert.Empty(step.AppliedInputs);
        var diagnostic = Assert.Single(step.Diagnostics);
        Assert.Equal("SCN-003", diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.False(result.Passed);
        Assert.False(simulator.Read("Run").BoolValue);
    }

    // ---- Rung scan order -------------------------------------------------------------------------------------

    [Fact]
    public void CoilWrite_ReachesLaterNetworksInTheSameScan()
    {
        var program = ProgramOf(
            Network(
                "N1",
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C1", Variable = "Start" },
                    new OutputCoil { Id = "K1", Variable = "Run" },
                    PowerRailRight.Create()
                ],
                Wire(LadderNetwork.LeftRailId, "C1"),
                Wire("C1", "K1")),
            Network(
                "N2",
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C2", Variable = "Run" },
                    new OutputCoil { Id = "K2", Variable = "Lamp" },
                    PowerRailRight.Create()
                ],
                Wire(LadderNetwork.LeftRailId, "C2"),
                Wire("C2", "K2")));

        var simulator = Factory.Create(program, [Bool("Start"), Bool("Run"), Bool("Lamp")], 10);
        Set(simulator, "Start", true);
        simulator.StepScan();

        Assert.True(simulator.Read("Run").BoolValue);
        Assert.True(simulator.Read("Lamp").BoolValue); // same scan, following rung
    }

    [Fact]
    public void ContactOfANetwork_SeesThePreviousScanValue_NotItsOwnCoil()
    {
        // Same program with the rungs swapped: the coil of N2 is only visible to N1 on the next scan.
        var program = ProgramOf(
            Network(
                "N1",
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C1", Variable = "Run" },
                    new OutputCoil { Id = "K1", Variable = "Lamp" },
                    PowerRailRight.Create()
                ],
                Wire(LadderNetwork.LeftRailId, "C1"),
                Wire("C1", "K1")),
            Network(
                "N2",
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C2", Variable = "Start" },
                    new OutputCoil { Id = "K2", Variable = "Run" },
                    PowerRailRight.Create()
                ],
                Wire(LadderNetwork.LeftRailId, "C2"),
                Wire("C2", "K2")));

        var simulator = Factory.Create(program, [Bool("Start"), Bool("Run"), Bool("Lamp")], 10);
        Set(simulator, "Start", true);

        simulator.StepScan();
        Assert.True(simulator.Read("Run").BoolValue);
        Assert.False(simulator.Read("Lamp").BoolValue); // N1 ran before N2 wrote Run

        simulator.StepScan();
        Assert.True(simulator.Read("Lamp").BoolValue);
    }

    [Fact]
    public void PositiveEdgeContactsInDifferentNetworks_EachDetectTheirOwnEdge()
    {
        // IR element ids are unique inside one network only, so two networks may both name a contact "C1".
        // Each rung must keep its own edge memory: both coils have to fire in the same scan.
        var program = ProgramOf(
            Network(
                "N1",
                [
                    PowerRailLeft.Create(),
                    new PositiveEdgeContact { Id = "C1", Variable = "Pulse" },
                    new OutputCoil { Id = "K1", Variable = "EdgeA" },
                    PowerRailRight.Create()
                ],
                Wire(LadderNetwork.LeftRailId, "C1"),
                Wire("C1", "K1")),
            Network(
                "N2",
                [
                    PowerRailLeft.Create(),
                    new PositiveEdgeContact { Id = "C1", Variable = "Pulse" },
                    new OutputCoil { Id = "K1", Variable = "EdgeB" },
                    PowerRailRight.Create()
                ],
                Wire(LadderNetwork.LeftRailId, "C1"),
                Wire("C1", "K1")));

        var simulator = Factory.Create(program, [Bool("Pulse"), Bool("EdgeA"), Bool("EdgeB")], 10);

        simulator.StepScan();
        Assert.False(simulator.Read("EdgeA").BoolValue);

        Set(simulator, "Pulse", true);
        var scan = simulator.StepScan();

        Assert.Empty(scan.Diagnostics);
        Assert.True(simulator.Read("EdgeA").BoolValue);
        Assert.True(simulator.Read("EdgeB").BoolValue);

        simulator.StepScan(); // level held: neither rung fires again
        Assert.False(simulator.Read("EdgeA").BoolValue);
        Assert.False(simulator.Read("EdgeB").BoolValue);
    }

    // ---- Reset -----------------------------------------------------------------------------------------------

    [Fact]
    public void Reset_RestoresInitialValuesAndClearsEdgeAndInstanceState()
    {
        var program = ProgramOf(
            Network(
                "N1",
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "C1", Variable = "Start" },
                    new TimerOn { Id = "T1", Instance = "Ton1", Preset = "T#30ms" },
                    PowerRailRight.Create()
                ],
                Wire(LadderNetwork.LeftRailId, "C1"),
                Wire("C1", "T1")),
            Network(
                "N2",
                [
                    PowerRailLeft.Create(),
                    new PositiveEdgeContact { Id = "C2", Variable = "Pulse" },
                    new OutputCoil { Id = "K1", Variable = "Edge" },
                    PowerRailRight.Create()
                ],
                Wire(LadderNetwork.LeftRailId, "C2"),
                Wire("C2", "K1")));

        var variables = new VariableDefinition[] { Bool("Start"), Bool("Pulse", "true"), Bool("Edge"), Instance("Ton1", "TON") };
        var simulator = Factory.Create(program, variables, 10);
        Set(simulator, "Start", true);

        simulator.StepScan();
        Assert.True(simulator.Read("Edge").BoolValue); // first scan of the contact is an edge
        Assert.Equal(TimeSpan.FromMilliseconds(10), simulator.Read("Ton1.ET").TimeValue);

        simulator.StepScan();
        simulator.StepScan();
        Assert.True(simulator.Read("Ton1.Q").BoolValue);
        Assert.Equal(TimeSpan.FromMilliseconds(30), simulator.Read("Ton1.ET").TimeValue);
        Assert.False(simulator.Read("Edge").BoolValue);

        simulator.Reset();

        Assert.Equal(0, simulator.ScanCount);
        Assert.Equal(TimeSpan.Zero, simulator.Read("Ton1.ET").TimeValue);
        Assert.False(simulator.Read("Ton1.Q").BoolValue);
        Assert.False(simulator.Read("Start").BoolValue);      // no declared initial value
        Assert.True(simulator.Read("Pulse").BoolValue);       // declared initial value "true"
        Assert.False(simulator.Read("Edge").BoolValue);

        simulator.StepScan();
        Assert.True(simulator.Read("Edge").BoolValue); // edge memory was cleared by Reset
    }

    // ---- settleScans -----------------------------------------------------------------------------------------

    [Fact]
    public void SettleScansBelowOne_IsClampedToOneWithWarning()
    {
        var simulator = Factory.Create(TimerProgram(), TimerVariables, 10);
        var runner = new LadderScenarioRunner(simulator, ProjectOf(TimerVariables));

        var scenario = new VerificationScenario
        {
            Id = "SC-CLAMP",
            Title = "settleScans 0",
            Steps = [new ScenarioStep { SettleScans = 0, Assertions = [EqualsValue("Ton1.ET", "T#0ms")] }]
        };

        var result = runner.Run(scenario);

        var step = Assert.Single(result.Steps);
        Assert.Equal(1, step.ScansExecuted);
        Assert.Equal(1, result.TotalScans);
        Assert.Contains(step.Diagnostics, d => d.Code == "SCN-005" && d.Severity == DiagnosticSeverity.Warning);
        Assert.True(step.Passed); // a clamp is a warning, not a failed step
        Assert.True(result.Passed);
    }

    [Fact]
    public void SettleScans_LetsATimerReachItsPresetInOneStep()
    {
        var simulator = Factory.Create(TimerProgram(), TimerVariables, 10);
        var runner = new LadderScenarioRunner(simulator, ProjectOf(TimerVariables));

        var scenario = new VerificationScenario
        {
            Id = "SC-SETTLE",
            Title = "three settle scans elapse a 30 ms TON",
            Steps =
            [
                new ScenarioStep
                {
                    SetInputs = new Dictionary<string, string> { ["Start"] = "true" },
                    SettleScans = 3,
                    Assertions = [IsTrue("Ton1.Q"), EqualsValue("Ton1.ET", "T#30ms")]
                }
            ]
        };

        var result = runner.Run(scenario);

        Assert.True(result.Passed, string.Join(" | ", result.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Equal(3, result.TotalScans);
        Assert.Equal("T#30ms", Assert.Single(result.Steps[0].Assertions, a => a.Variable == "Ton1.ET").Actual);
    }

    // ---- Invalid input diagnostics ---------------------------------------------------------------------------

    [Fact]
    public void InvalidScenarioInputs_AreDiagnosedPerPairAndTheRunContinues()
    {
        var simulator = Factory.Create(TimerProgram(), TimerVariables, 10);
        var runner = new LadderScenarioRunner(simulator, ProjectOf(TimerVariables));

        var scenario = new VerificationScenario
        {
            Id = "SC-BAD-INPUTS",
            Title = "unknown, unparsable and read-only inputs",
            Steps =
            [
                new ScenarioStep
                {
                    Comment = "every pair is refused, the step still settles and asserts",
                    SetInputs = new Dictionary<string, string>
                    {
                        ["Ghost"] = "true",   // SCN-001 not in the program
                        ["Start"] = "banana", // SCN-002 not a BOOL literal
                        ["Ton1.Q"] = "true",  // SCN-003 instance member is read-only
                        ["Ton1"] = "true"     // SCN-001 instance root has no scalar value
                    },
                    Assertions = [IsFalse("Ton1.Q")]
                },
                new ScenarioStep
                {
                    Comment = "a later step still runs against the unchanged state",
                    Assertions = [EqualsValue("Ton1.ET", "T#0ms")]
                }
            ]
        };

        var result = runner.Run(scenario);

        Assert.False(result.Passed);
        Assert.Equal(2, result.Steps.Count);
        Assert.False(result.Steps[0].Passed);
        Assert.True(result.Steps[1].Passed);
        Assert.Empty(result.Steps[0].AppliedInputs);

        var stepDiagnostics = result.Steps[0].Diagnostics;
        Assert.Equal(2, stepDiagnostics.Count(d => d.Code == "SCN-001"));
        Assert.Contains(stepDiagnostics, d => d.Code == "SCN-002" && d.Message.Contains("banana"));
        Assert.Contains(stepDiagnostics, d => d.Code == "SCN-003" && d.Message.Contains("Ton1.Q"));
        Assert.All(stepDiagnostics, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
        Assert.Contains(result.Diagnostics, d => d.Code == "SCN-001");
    }

    // ---- Cancellation ----------------------------------------------------------------------------------------

    [Fact]
    public void CancelledBeforeStart_ExecutesNothingAndReportsIt()
    {
        var simulator = Factory.Create(TimerProgram(), TimerVariables, 10);
        var runner = new LadderScenarioRunner(simulator, ProjectOf(TimerVariables));

        var scenario = new VerificationScenario
        {
            Id = "SC-CANCEL-EARLY",
            Title = "already cancelled",
            Steps = [new ScenarioStep { SetInputs = new Dictionary<string, string> { ["Start"] = "true" }, Assertions = [IsTrue("Ton1.Q")] }]
        };

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = runner.Run(scenario, cancellation.Token);

        Assert.False(result.Passed);
        Assert.Empty(result.Steps);
        Assert.Equal(0, result.TotalScans);
        Assert.Equal(0, simulator.ScanCount);
        Assert.Contains(result.Diagnostics, d => d.Code == "SCN-010");
    }

    [Fact]
    public void CancelledMidStep_StopsScanningAndKeepsThePartialReport()
    {
        var inner = Factory.Create(TimerProgram(), TimerVariables, 10);
        using var cancellation = new CancellationTokenSource();
        var simulator = new ScanHookSimulator(inner, () => cancellation.Cancel());
        var runner = new LadderScenarioRunner(simulator, ProjectOf(TimerVariables));

        var scenario = new VerificationScenario
        {
            Id = "SC-CANCEL-MID",
            Title = "cancelled during the first step",
            Steps =
            [
                new ScenarioStep
                {
                    SetInputs = new Dictionary<string, string> { ["Start"] = "true" },
                    SettleScans = 5,
                    Assertions = [IsTrue("Ton1.Q")]
                },
                new ScenarioStep { SettleScans = 2, Assertions = [IsTrue("Ton1.Q")] }
            ]
        };

        var result = runner.Run(scenario, cancellation.Token);

        Assert.False(result.Passed);
        var step = Assert.Single(result.Steps);           // the second step never ran
        Assert.Equal(1, step.ScansExecuted);
        Assert.Empty(step.Assertions);                     // assertions are not evaluated on a half-settled state
        Assert.False(step.Passed);
        Assert.Equal(1, result.TotalScans);
        Assert.Equal(1, inner.ScanCount);
        Assert.Contains(result.Diagnostics, d => d.Code == "SCN-010");
    }

    /// <summary>Delegating simulator that runs <c>onScan</c> after every scan, so a test can cancel deterministically mid-step.</summary>
    private sealed class ScanHookSimulator(ILadderSimulator inner, Action onScan) : ILadderSimulator
    {
        public LadderProgram Program => inner.Program;
        public int ScanCycleMs => inner.ScanCycleMs;
        public int ScanCount => inner.ScanCount;
        public IReadOnlyList<string> Inputs => inner.Inputs;
        public IReadOnlyList<string> Outputs => inner.Outputs;
        public bool TrySetInput(string variable, string valueText) => inner.TrySetInput(variable, valueText);
        public bool TrySetInput(string variable, LadderValue value) => inner.TrySetInput(variable, value);
        public LadderValue Read(string variable) => inner.Read(variable);
        public IReadOnlyDictionary<string, LadderValue> Snapshot() => inner.Snapshot();
        public void Reset() => inner.Reset();

        public LadderScanResult StepScan()
        {
            var result = inner.StepScan();
            onScan();
            return result;
        }
    }
}
