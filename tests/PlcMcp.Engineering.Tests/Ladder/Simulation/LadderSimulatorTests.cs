using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Simulation;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using Xunit;

namespace PlcMcp.Engineering.Tests.Ladder.Simulation;

/// <summary>
/// Behaviour of the Level-1 ladder simulator, driven only through <see cref="ILadderSimulator"/>.
/// Every case builds its IR by hand with the Wave-0 contracts, so the tests fail when the scan semantics drift.
/// </summary>
public class LadderSimulatorTests
{
    private static readonly ILadderSimulatorFactory Factory = LadderSimulatorFactory.Instance;

    // ---- Builders --------------------------------------------------------------------------------------------

    private static LadderProgram ProgramOf(params LadderNetwork[] networks) => new("P-SIM", "Simulation", networks);

    private static LadderNetwork Network(string id, LadderElement[] elements, params LadderConnection[] connections)
        => new(id, null, null, elements, connections, []);

    private static LadderConnection Wire(string from, string to) => new(from, LadderElement.OutPort, to, LadderElement.InPort);

    private static VariableDefinition Bool(string name, string? initialValue = null)
        => new() { Name = name, DataType = "BOOL", Kind = VariableKind.Internal, InitialValue = initialValue };

    private static VariableDefinition Instance(string name, string dataType)
        => new() { Name = name, DataType = dataType, Kind = VariableKind.Instance };

    /// <summary>Classic start/stop station with seal-in: Start (NO) parallel to Run (NO), both in series with Stop (NC).</summary>
    private static LadderNetwork SealInNetwork() => Network(
        "N1",
        [
            PowerRailLeft.Create(),
            new NormallyOpenContact { Id = "C1", Variable = "Start", Comment = "start pushbutton" },
            new NormallyOpenContact { Id = "C2", Variable = "Run", Comment = "seal-in" },
            new NormallyClosedContact { Id = "C3", Variable = "Stop", Comment = "stop pushbutton" },
            new OutputCoil { Id = "K1", Variable = "Run" },
            PowerRailRight.Create()
        ],
        Wire(LadderNetwork.LeftRailId, "C1"),
        Wire(LadderNetwork.LeftRailId, "C2"),
        Wire("C1", "C3"),
        Wire("C2", "C3"),
        Wire("C3", "K1"));

    /// <summary>TON fed by Start; its Q drives the Done coil in the next network.</summary>
    private static LadderProgram TimerProgram(string preset) => ProgramOf(
        Network(
            "N1",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new TimerOn { Id = "T1", Instance = "Ton1", Preset = preset },
                PowerRailRight.Create()
            ],
            Wire(LadderNetwork.LeftRailId, "C1"),
            Wire("C1", "T1")),
        Network(
            "N2",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C2", Variable = "Ton1.Q" },
                new OutputCoil { Id = "K1", Variable = "Done" },
                PowerRailRight.Create()
            ],
            Wire(LadderNetwork.LeftRailId, "C2"),
            Wire("C2", "K1")));

    /// <summary>CTU counting rising edges of Pulse, reset by Rst; its Q drives the Done coil in the next network.</summary>
    private static LadderProgram CounterProgram(string preset) => ProgramOf(
        Network(
            "N1",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Pulse" },
                new CounterUp { Id = "CN1", Instance = "Cnt1", Preset = preset, Reset = "Rst" },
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

    // ---- Start / stop with seal-in ----------------------------------------------------------------------------

    [Fact]
    public void SealIn_StartLatchesRun_AndStopDropsIt()
    {
        var simulator = Factory.Create(ProgramOf(SealInNetwork()), [Bool("Start"), Bool("Stop"), Bool("Run")], 10);

        simulator.StepScan();
        Assert.False(simulator.Read("Run").BoolValue);

        simulator.TrySetInput("Start", true);
        simulator.StepScan();
        Assert.True(simulator.Read("Run").BoolValue);

        // Start released: only the seal-in contact keeps the rung energised.
        simulator.TrySetInput("Start", false);
        simulator.StepScan();
        Assert.True(simulator.Read("Run").BoolValue);

        simulator.TrySetInput("Stop", true);
        simulator.StepScan();
        Assert.False(simulator.Read("Run").BoolValue);

        // Both buttons released: the latch must stay dropped (no self-retrigger).
        simulator.TrySetInput("Stop", false);
        simulator.StepScan();
        Assert.False(simulator.Read("Run").BoolValue);
        Assert.Equal(5, simulator.ScanCount);
    }

    [Fact]
    public void InputsAndOutputs_SeparateTagsWrittenByElements()
    {
        var simulator = Factory.Create(ProgramOf(SealInNetwork()), [Bool("Start"), Bool("Stop"), Bool("Run")], 10);

        Assert.Equal(new[] { "Start", "Stop" }, simulator.Inputs);
        Assert.Equal(new[] { "Run" }, simulator.Outputs);
        Assert.Equal(3, simulator.Snapshot().Count);
        Assert.True(simulator.Snapshot().ContainsKey("Run"));
        Assert.True(simulator.Snapshot().ContainsKey("Start"));
    }

    [Fact]
    public void InputTags_ArePreservedAcrossScans_AndResetRestoresInitialValues()
    {
        var simulator = Factory.Create(ProgramOf(SealInNetwork()), [Bool("Start"), Bool("Stop"), Bool("Run", "true")], 10);

        Assert.True(simulator.Read("Run").BoolValue); // declared initial value, not a scan result

        simulator.StepScan();
        Assert.True(simulator.Read("Run").BoolValue); // held by its own seal-in contact

        simulator.TrySetInput("Start", true);
        simulator.StepScan();
        simulator.Reset();

        Assert.Equal(0, simulator.ScanCount);
        Assert.True(simulator.Read("Run").BoolValue); // initial value again
        Assert.False(simulator.Read("Start").BoolValue);
    }

    // ---- TON --------------------------------------------------------------------------------------------------

    [Fact]
    public void TimerOn_DoesNotReachPresetEarly_AndSetsQWhenElapsed()
    {
        var simulator = Factory.Create(TimerProgram("T#30ms"), [Bool("Start"), Bool("Done")], 10);
        simulator.TrySetInput("Start", true);

        var first = simulator.StepScan();
        Assert.False(simulator.Read("Ton1.Q").BoolValue);
        Assert.Equal(TimeSpan.FromMilliseconds(10), simulator.Read("Ton1.ET").TimeValue);
        Assert.Empty(first.Diagnostics);

        simulator.StepScan();
        Assert.False(simulator.Read("Ton1.Q").BoolValue);
        Assert.Equal(TimeSpan.FromMilliseconds(20), simulator.Read("Ton1.ET").TimeValue);
        Assert.False(simulator.Read("Done").BoolValue);

        simulator.StepScan(); // ET reaches PT on the third scan
        Assert.True(simulator.Read("Ton1.Q").BoolValue);
        Assert.Equal(TimeSpan.FromMilliseconds(30), simulator.Read("Ton1.ET").TimeValue);
        Assert.True(simulator.Read("Done").BoolValue);

        simulator.StepScan(); // ET saturates at PT
        Assert.Equal(TimeSpan.FromMilliseconds(30), simulator.Read("Ton1.ET").TimeValue);
    }

    [Fact]
    public void TimerOn_ResetsWhenInputFalls()
    {
        var simulator = Factory.Create(TimerProgram("T#30ms"), [Bool("Start"), Bool("Done")], 10);
        simulator.TrySetInput("Start", true);
        simulator.StepScan();
        simulator.StepScan();
        simulator.StepScan();
        Assert.True(simulator.Read("Ton1.Q").BoolValue);

        simulator.TrySetInput("Start", false);
        simulator.StepScan();

        Assert.False(simulator.Read("Ton1.Q").BoolValue);
        Assert.Equal(TimeSpan.Zero, simulator.Read("Ton1.ET").TimeValue);
        Assert.False(simulator.Read("Done").BoolValue);
    }

    [Fact]
    public void TimerOff_HoldsQForPresetAfterInputFalls()
    {
        var program = ProgramOf(Network(
            "N1",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new TimerOff { Id = "T2", Instance = "Tof1", Preset = "T#20ms" },
                PowerRailRight.Create()
            ],
            Wire(LadderNetwork.LeftRailId, "C1"),
            Wire("C1", "T2")));

        var simulator = Factory.Create(program, [Bool("Start")], 10);

        simulator.TrySetInput("Start", true);
        simulator.StepScan();
        Assert.True(simulator.Read("Tof1.Q").BoolValue);
        Assert.Equal(TimeSpan.Zero, simulator.Read("Tof1.ET").TimeValue);

        simulator.TrySetInput("Start", false);
        simulator.StepScan();
        Assert.True(simulator.Read("Tof1.Q").BoolValue);
        Assert.Equal(TimeSpan.FromMilliseconds(10), simulator.Read("Tof1.ET").TimeValue);

        simulator.StepScan();
        Assert.False(simulator.Read("Tof1.Q").BoolValue);
        Assert.Equal(TimeSpan.FromMilliseconds(20), simulator.Read("Tof1.ET").TimeValue);
    }

    // ---- CTU / CTD --------------------------------------------------------------------------------------------

    [Fact]
    public void CounterUp_CountsEdgesToPreset_ThenSetsQ()
    {
        var simulator = Factory.Create(CounterProgram("3"), [Bool("Pulse"), Bool("Rst"), Bool("Done")], 10);
        simulator.StepScan();

        Assert.Equal(0, simulator.Read("Cnt1.CV").IntValue);

        for (var count = 1; count <= 3; count++)
        {
            simulator.TrySetInput("Pulse", true);
            simulator.StepScan();
            Assert.Equal(count, simulator.Read("Cnt1.CV").IntValue);
            Assert.Equal(count >= 3, simulator.Read("Cnt1.Q").BoolValue);

            simulator.TrySetInput("Pulse", false);
            simulator.StepScan();
            Assert.Equal(count, simulator.Read("Cnt1.CV").IntValue); // held level is not an edge
        }

        Assert.True(simulator.Read("Done").BoolValue);
    }

    [Fact]
    public void CounterUp_ResetInputClearsCountAndQ()
    {
        var simulator = Factory.Create(CounterProgram("2"), [Bool("Pulse"), Bool("Rst"), Bool("Done")], 10);
        simulator.StepScan();

        simulator.TrySetInput("Pulse", true);
        simulator.StepScan();
        simulator.TrySetInput("Pulse", false);
        simulator.StepScan();
        simulator.TrySetInput("Pulse", true);
        simulator.StepScan();
        Assert.Equal(2, simulator.Read("Cnt1.CV").IntValue);
        Assert.True(simulator.Read("Cnt1.Q").BoolValue);
        Assert.True(simulator.Read("Done").BoolValue);

        simulator.TrySetInput("Rst", true);
        simulator.StepScan();

        Assert.Equal(0, simulator.Read("Cnt1.CV").IntValue);
        Assert.False(simulator.Read("Cnt1.Q").BoolValue);
        Assert.False(simulator.Read("Done").BoolValue);
    }

    [Fact]
    public void CounterDown_LoadsPreset_ThenCountsDownToZero()
    {
        var program = ProgramOf(Network(
            "N1",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Pulse" },
                new CounterDown { Id = "CN2", Instance = "Cnt2", Preset = "2", Load = "Load" },
                PowerRailRight.Create()
            ],
            Wire(LadderNetwork.LeftRailId, "C1"),
            Wire("C1", "CN2")));

        var simulator = Factory.Create(program, [Bool("Pulse"), Bool("Load")], 10);

        simulator.TrySetInput("Load", true);
        simulator.StepScan();
        Assert.Equal(2, simulator.Read("Cnt2.CV").IntValue);
        Assert.False(simulator.Read("Cnt2.Q").BoolValue);

        simulator.TrySetInput("Load", false);
        simulator.StepScan();
        simulator.TrySetInput("Pulse", true);
        simulator.StepScan();
        Assert.Equal(1, simulator.Read("Cnt2.CV").IntValue);

        simulator.TrySetInput("Pulse", false);
        simulator.StepScan();
        simulator.TrySetInput("Pulse", true);
        simulator.StepScan();
        Assert.Equal(0, simulator.Read("Cnt2.CV").IntValue);
        Assert.True(simulator.Read("Cnt2.Q").BoolValue);
    }

    // ---- Contacts ---------------------------------------------------------------------------------------------

    [Fact]
    public void PositiveEdgeContact_ConductsForExactlyOneScan()
    {
        var program = ProgramOf(Network(
            "N1",
            [
                PowerRailLeft.Create(),
                new PositiveEdgeContact { Id = "C1", Variable = "Pulse" },
                new OutputCoil { Id = "K1", Variable = "Edge" },
                PowerRailRight.Create()
            ],
            Wire(LadderNetwork.LeftRailId, "C1"),
            Wire("C1", "K1")));

        var simulator = Factory.Create(program, [Bool("Pulse"), Bool("Edge")], 10);

        simulator.StepScan();
        Assert.False(simulator.Read("Edge").BoolValue);

        simulator.TrySetInput("Pulse", true);
        simulator.StepScan();
        Assert.True(simulator.Read("Edge").BoolValue);

        simulator.StepScan(); // level held, but no new edge
        Assert.False(simulator.Read("Edge").BoolValue);
    }

    // ---- Diagnostics ------------------------------------------------------------------------------------------

    [Fact]
    public void UnknownVariable_IsReportedOnce_AndBlocksTheRung()
    {
        var program = ProgramOf(Network(
            "N1",
            [
                PowerRailLeft.Create(),
                new Compare { Id = "CMP1", Operator = "GT", OperandA = "Ghost", OperandB = "0" },
                new OutputCoil { Id = "K1", Variable = "Run" },
                PowerRailRight.Create()
            ],
            Wire(LadderNetwork.LeftRailId, "CMP1"),
            Wire("CMP1", "K1")));

        var simulator = Factory.Create(program, [Bool("Run")], 10);
        var result = simulator.StepScan();

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(LadderSimulationCodes.UnknownVariable, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("CMP1", diagnostic.ElementId);
        Assert.False(simulator.Read("Run").BoolValue);
        Assert.Equal(1, result.ScanIndex);
        Assert.Equal(10, result.ElapsedMs);
    }

    [Fact]
    public void UnsupportedElements_AreReportedAndNeverExecuted()
    {
        var program = ProgramOf(
            Network(
                "N1",
                [
                    PowerRailLeft.Create(),
                    new FunctionBlockCall { Id = "FB1", BlockType = "RS", Instance = "Rs1" },
                    PowerRailRight.Create()
                ],
                Wire(LadderNetwork.LeftRailId, "FB1")),
            Network(
                "N2",
                [
                    PowerRailLeft.Create(),
                    new VendorInstruction { Id = "V1", Vendor = "Mitsubishi", InstructionCode = "PLS", Operands = ["M10"] },
                    PowerRailRight.Create()
                ],
                Wire(LadderNetwork.LeftRailId, "V1")));

        var simulator = Factory.Create(program, [], 10);
        var result = simulator.StepScan();

        Assert.Equal(2, result.Diagnostics.Count);
        Assert.All(result.Diagnostics, d => Assert.Equal(LadderSimulationCodes.UnsupportedElement, d.Code));
        Assert.All(result.Diagnostics, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
        Assert.Contains(result.Diagnostics, d => d.ElementId == "FB1");
        Assert.Contains(result.Diagnostics, d => d.ElementId == "V1");
    }

    [Fact]
    public void MalformedPreset_IsReportedAndTheBlockUsesZero()
    {
        var simulator = Factory.Create(TimerProgram("abc"), [Bool("Start"), Bool("Done")], 10);
        simulator.TrySetInput("Start", true);

        var result = simulator.StepScan();

        Assert.Contains(result.Diagnostics, d => d.Code == LadderSimulationCodes.InvalidPreset && d.ElementId == "T1");
        Assert.True(simulator.Read("Ton1.Q").BoolValue); // preset 0 → Q immediately, never a hang
    }

    // ---- Contract surface -------------------------------------------------------------------------------------

    [Fact]
    public void TimerInstanceMembers_AreInferredAndReadOnlyToScenarios()
    {
        var simulator = Factory.Create(TimerProgram("T#30ms"), [Bool("Start"), Bool("Done"), Instance("Ton1", "TON")], 10);

        Assert.Equal(new[] { "Start" }, simulator.Inputs);
        Assert.Equal(new[] { "Ton1.Q", "Ton1.ET", "Done" }, simulator.Outputs);

        Assert.False(simulator.TrySetInput("Ton1.Q", "true"));   // composite member
        Assert.False(simulator.TrySetInput("Ton1", "true"));     // instance root
        Assert.False(simulator.TrySetInput("Nope", "true"));     // unknown
        Assert.False(simulator.TrySetInput("Start", "banana"));  // unparsable BOOL

        Assert.True(simulator.TrySetInput("Start", "1"));
        Assert.True(simulator.TrySetInput("Start", LadderValue.Of(false)));
        Assert.False(simulator.Read("Start").BoolValue);

        Assert.True(simulator.Read("Ton1").IsUnknown);
        Assert.True(simulator.Read("Missing").IsUnknown);
        Assert.True(simulator.Read("Ton1.Q").IsFalse());
    }

    [Fact]
    public void Factory_RejectsNonPositiveScanCycle()
    {
        var program = ProgramOf(SealInNetwork());

        Assert.Throws<ArgumentOutOfRangeException>(() => Factory.Create(program, [], 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Factory.Create(program, [], -5));

        var simulator = Factory.Create(program, [], 20);
        Assert.Equal(20, simulator.ScanCycleMs);
        Assert.Same(program, simulator.Program);
        Assert.Equal(0, simulator.ScanCount);
    }

    [Fact]
    public void TimerPulse_ProducesOneShotPulseThatIgnoresTheFallingInput()
    {
        var program = ProgramOf(Network(
            "N1",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Start" },
                new TimerPulse { Id = "T3", Instance = "Tp1", Preset = "T#20ms" },
                PowerRailRight.Create()
            ],
            Wire(LadderNetwork.LeftRailId, "C1"),
            Wire("C1", "T3")));

        var simulator = Factory.Create(program, [Bool("Start")], 10);

        simulator.StepScan();
        Assert.False(simulator.Read("Tp1.Q").BoolValue);

        simulator.TrySetInput("Start", true);
        simulator.StepScan(); // rising edge starts the pulse
        Assert.True(simulator.Read("Tp1.Q").BoolValue);
        Assert.Equal(TimeSpan.Zero, simulator.Read("Tp1.ET").TimeValue);

        simulator.TrySetInput("Start", false);
        simulator.StepScan(); // input already dropped, the pulse still runs
        Assert.True(simulator.Read("Tp1.Q").BoolValue);
        Assert.Equal(TimeSpan.FromMilliseconds(10), simulator.Read("Tp1.ET").TimeValue);

        simulator.StepScan();
        Assert.False(simulator.Read("Tp1.Q").BoolValue);
        Assert.Equal(TimeSpan.FromMilliseconds(20), simulator.Read("Tp1.ET").TimeValue);
    }

    [Fact]
    public void CounterUpDown_TracksBothDirectionsAndLoad()
    {
        var program = ProgramOf(Network(
            "N1",
            [
                PowerRailLeft.Create(),
                new NormallyOpenContact { Id = "C1", Variable = "Up" },
                new CounterUpDown { Id = "CN3", Instance = "Cnt3", Preset = "2", CountDown = "Dn", Reset = "Rst", Load = "Load" },
                PowerRailRight.Create()
            ],
            Wire(LadderNetwork.LeftRailId, "C1"),
            Wire("C1", "CN3")));

        var simulator = Factory.Create(program, [Bool("Up"), Bool("Dn"), Bool("Rst"), Bool("Load")], 10);

        simulator.StepScan();
        Assert.Equal(0, simulator.Read("Cnt3.CV").IntValue);
        Assert.True(simulator.Read("Cnt3.QD").BoolValue); // CV = 0 → down limit reached
        Assert.False(simulator.Read("Cnt3.QU").BoolValue);

        simulator.TrySetInput("Up", true);
        simulator.StepScan();
        Assert.Equal(1, simulator.Read("Cnt3.CV").IntValue);
        Assert.False(simulator.Read("Cnt3.QD").BoolValue);

        simulator.TrySetInput("Up", false);
        simulator.TrySetInput("Dn", true);
        simulator.StepScan();
        Assert.Equal(0, simulator.Read("Cnt3.CV").IntValue);
        Assert.True(simulator.Read("Cnt3.QD").BoolValue);

        simulator.TrySetInput("Load", true);
        simulator.StepScan();
        Assert.Equal(2, simulator.Read("Cnt3.CV").IntValue);
        Assert.True(simulator.Read("Cnt3.QU").BoolValue);
    }
}

/// <summary>Test-side conveniences: a bool overload for scenario input and a readable "is FALSE" assertion.</summary>
internal static class LadderSimulatorTestExtensions
{
    public static bool TrySetInput(this ILadderSimulator simulator, string variable, bool value)
        => simulator.TrySetInput(variable, LadderValue.Of(value));

    public static bool IsFalse(this LadderValue value) => value.Kind == LadderValueKind.Bool && !value.BoolValue;
}
