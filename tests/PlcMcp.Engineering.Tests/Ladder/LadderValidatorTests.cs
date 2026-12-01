using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Validation;
using PlcMcp.Engineering.Models;
using Xunit;

namespace PlcMcp.Engineering.Tests.Ladder;

/// <summary>
/// Structural validation of the ladder IR (LDR-1xx family). Every diagnostic code has at least one positive case,
/// plus negative cases (rule switched off by options) so the gate stays tunable without changing call sites.
/// <para>Code table owned by this stage (LDR-0xx = IR parsing, LDR-2xx = <see cref="LadderConditionGraph"/>):</para>
/// <code>
/// LDR-101 Error   dangling In port      LDR-121 Warning always-on rung
/// LDR-102 Error   dangling Out port     LDR-130 Error   timer/counter without instance name
/// LDR-103 Error   unknown endpoint      LDR-131 Error   timer/counter without preset
/// LDR-104 Error   port not on element   LDR-132 Error   arm not declared by InstanceMembers
/// LDR-105 Warning duplicate edge        LDR-133 Warning arm of an undeclared instance
/// LDR-106 Warning self loop             LDR-134 Warning duplicate instance name
/// LDR-110 Warning duplicate coil        LDR-140 Error   branch without exit
/// LDR-111 Warning duplicate coil (multi network)  LDR-141 Error   power-flow cycle
/// LDR-120 Warning rail-to-rail short    LDR-150 Error   missing/duplicated rail
///                                       LDR-151 Error   duplicate element id
///                                       LDR-152 Warning unpowered network
/// </code>
/// </summary>
public class LadderValidatorTests
{
    private static LadderConnection Wire(string from, string to)
        => new(from, LadderElement.OutPort, to, LadderElement.InPort);

    private static LadderNetwork Net(IEnumerable<LadderElement> extras, params LadderConnection[] wires)
    {
        var elements = new List<LadderElement> { PowerRailLeft.Create() };
        elements.AddRange(extras);
        elements.Add(PowerRailRight.Create());
        return new LadderNetwork("N1", null, null, elements, wires, []);
    }

    private static LadderNetwork NetWithId(string id, IEnumerable<LadderElement> extras, params LadderConnection[] wires)
    {
        var elements = new List<LadderElement> { PowerRailLeft.Create() };
        elements.AddRange(extras);
        elements.Add(PowerRailRight.Create());
        return new LadderNetwork(id, null, null, elements, wires, []);
    }

    private static LadderProgram Prog(params LadderNetwork[] networks) => new("P1", "test", networks);

    private static NormallyOpenContact No(string id, string? variable = null)
        => new() { Id = id, Variable = variable ?? id };

    private static OutputCoil Coil(string id, string? variable = null)
        => new() { Id = id, Variable = variable ?? id };

    /// <summary>A structurally sound two-network program: seal-in rung plus a timer status rung.</summary>
    private static LadderProgram CleanProgram() => Prog(
        Net([No("C1", "Start"), new NormallyClosedContact { Id = "C2", Variable = "Stop" }, Coil("K1", "Run"),
             new TimerOn { Id = "T1", Preset = "T#3s", Instance = "Ton1" }],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "C2"), Wire("C2", "K1"), Wire("C2", "T1")),
        NetWithId("N2", [No("C3", "Ton1.Q"), Coil("K2", "TimedOut")],
            Wire(LadderNetwork.LeftRailId, "C3"), Wire("C3", "K2")));

    private static IReadOnlyList<LadderDiagnostic> Validate(LadderProgram program) => new LadderValidator().Validate(program);

    private static LadderDiagnostic Single(IReadOnlyList<LadderDiagnostic> diagnostics, string code)
        => Assert.Single(diagnostics, d => d.Code == code);

    // ---- clean baseline -------------------------------------------------------------------------

    [Fact]
    public void CleanProgram_HasNoDiagnostics()
    {
        var diagnostics = Validate(CleanProgram());

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void EmptyProgram_HasNoDiagnostics()
    {
        Assert.Empty(Validate(new LadderProgram("P1", null, [])));
    }

    [Fact]
    public void Validate_IsDeterministic()
    {
        var program = CleanProgram();
        var first = Validate(program).Select(d => (d.Code, d.NetworkId, d.ElementId, d.Message)).ToList();
        var second = Validate(program).Select(d => (d.Code, d.NetworkId, d.ElementId, d.Message)).ToList();

        Assert.Equal(first, second);
    }

    [Fact]
    public void Validate_RejectsNullProgram()
    {
        Assert.Throws<ArgumentNullException>(() => new LadderValidator().Validate(null!));
    }

    [Fact]
    public void Codes_AreUniqueAndAllInTheLdr1xxFamily()
    {
        Assert.Equal(LadderValidator.Codes.Count, LadderValidator.Codes.Distinct(StringComparer.Ordinal).Count());
        Assert.All(LadderValidator.Codes, code => Assert.StartsWith("LDR-1", code, StringComparison.Ordinal));
        Assert.Equal(20, LadderValidator.Codes.Count);
    }

    // ---- 1. dangling ports ----------------------------------------------------------------------

    [Fact]
    public void DanglingInPort_ReportsLdr101()
    {
        // C2 feeds K2 but nothing feeds C2 itself.
        var program = Prog(Net([No("C1"), Coil("K1"), No("C2"), Coil("K2")],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1"), Wire("C2", "K2")));

        var diagnostic = Single(Validate(program), LadderValidator.DanglingInPort);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("C2", diagnostic.ElementId);
        Assert.Equal("N1", diagnostic.NetworkId);
    }

    [Fact]
    public void DanglingOutPort_ReportsLdr102()
    {
        var program = Prog(Net([No("C1")], Wire(LadderNetwork.LeftRailId, "C1")));

        var diagnostic = Single(Validate(program), LadderValidator.DanglingOutPort);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("C1", diagnostic.ElementId);
    }

    [Fact]
    public void DanglingOutPort_IsSuppressedByOption()
    {
        var program = Prog(Net([No("C1")], Wire(LadderNetwork.LeftRailId, "C1")));

        var diagnostics = new LadderValidator(new LadderValidatorOptions { RequireOutgoingConnection = false }).Validate(program);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void UnknownEndpoint_ReportsLdr103()
    {
        var program = Prog(Net([No("C1"), Coil("K1")],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1"), Wire("C1", "GHOST")));

        var diagnostic = Single(Validate(program), LadderValidator.UnknownConnectionEndpoint);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("GHOST", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PortNameMismatch_ReportsLdr104()
    {
        // A second edge leaving C1 from its "In" port: an In port can never be a source.
        var program = Prog(Net([No("C1"), Coil("K1")],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1"),
            new LadderConnection("C1", LadderElement.InPort, "K1", LadderElement.InPort)));

        var diagnostic = Single(Validate(program), LadderValidator.ConnectionPortMismatch);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("C1", diagnostic.ElementId);
    }

    [Fact]
    public void PortThatTheElementLacks_ReportsLdr104()
    {
        // RungComment owns no ports at all, so it can never be wired.
        var program = Prog(Net([No("C1"), Coil("K1"), new RungComment { Id = "CM1", Text = "note" }],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1"), Wire("C1", "CM1")));

        var diagnostic = Single(Validate(program), LadderValidator.ConnectionPortMismatch);

        Assert.Equal("CM1", diagnostic.ElementId);
    }

    [Fact]
    public void DuplicateEdge_ReportsLdr105()
    {
        var program = Prog(Net([No("C1"), Coil("K1")],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1"), Wire(LadderNetwork.LeftRailId, "C1")));

        var diagnostic = Single(Validate(program), LadderValidator.DuplicateConnection);

        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal(LadderNetwork.LeftRailId, diagnostic.ElementId);
    }

    [Fact]
    public void SelfLoop_ReportsLdr106()
    {
        var program = Prog(Net([No("C1"), Coil("K1")],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1"), Wire("C1", "C1")));

        var diagnostic = Single(Validate(program), LadderValidator.SelfLoopConnection);

        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("C1", diagnostic.ElementId);
        // A self edge must not be mistaken for a power-flow cycle.
        Assert.DoesNotContain(Validate(program), d => d.Code == LadderValidator.PowerFlowCycle);
    }

    // ---- 2. duplicate coil addresses ------------------------------------------------------------

    [Fact]
    public void DuplicateCoilInOneNetwork_ReportsLdr110()
    {
        var program = Prog(Net([No("C1"), Coil("K1", "Run"), Coil("K2", "Run")],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1"), Wire("C1", "K2")));

        var diagnostic = Single(Validate(program), LadderValidator.DuplicateCoil);

        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("K2", diagnostic.ElementId);
        Assert.Contains("K1, K2", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateCoilAcrossNetworks_ReportsLdr111()
    {
        var program = Prog(
            NetWithId("N1", [No("C1"), Coil("K1", "Run")], Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1")),
            NetWithId("N2", [No("C2"), Coil("K2", "Run")], Wire(LadderNetwork.LeftRailId, "C2"), Wire("C2", "K2")));

        var diagnostic = Single(Validate(program), LadderValidator.DuplicateCoilAcrossNetworks);

        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("N2", diagnostic.NetworkId);
        Assert.Equal("K2", diagnostic.ElementId);
        Assert.DoesNotContain(Validate(program), d => d.Code == LadderValidator.DuplicateCoil);
    }

    [Fact]
    public void DuplicateCoilAcrossNetworks_IsSuppressedByOption()
    {
        var program = Prog(
            NetWithId("N1", [No("C1"), Coil("K1", "Run")], Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1")),
            NetWithId("N2", [No("C2"), Coil("K2", "Run")], Wire(LadderNetwork.LeftRailId, "C2"), Wire("C2", "K2")));

        var diagnostics = new LadderValidator(new LadderValidatorOptions { ReportDuplicateCoilsAcrossNetworks = false }).Validate(program);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void SetAndResetOnTheSameAddress_IsNotADuplicateCoil()
    {
        // Latching a variable in two rungs is normal ladder practice.
        var program = Prog(
            NetWithId("N1", [No("C1"), new SetCoil { Id = "S1", Variable = "Latched" }],
                Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "S1")),
            NetWithId("N2", [No("C2"), new ResetCoil { Id = "R1", Variable = "Latched" }],
                Wire(LadderNetwork.LeftRailId, "C2"), Wire("C2", "R1")));

        Assert.Empty(Validate(program));
    }

    // ---- 3. rail short circuit / always on ------------------------------------------------------

    [Fact]
    public void RailToRailShort_ReportsLdr120()
    {
        var program = Prog(Net([], Wire(LadderNetwork.LeftRailId, LadderNetwork.RightRailId)));

        var diagnostic = Single(Validate(program), LadderValidator.RailShortCircuit);

        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal(LadderNetwork.RightRailId, diagnostic.ElementId);
        Assert.DoesNotContain(Validate(program), d => d.Code == LadderValidator.AlwaysOnRung);
    }

    [Fact]
    public void AlwaysOnRung_ReportsLdr121()
    {
        var program = Prog(Net([Coil("K1", "Always")], Wire(LadderNetwork.LeftRailId, "K1")));

        var diagnostic = Single(Validate(program), LadderValidator.AlwaysOnRung);

        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("K1", diagnostic.ElementId);
    }

    [Fact]
    public void AlwaysOnRung_IsSuppressedByOption()
    {
        var program = Prog(Net([Coil("K1", "Always")], Wire(LadderNetwork.LeftRailId, "K1")));

        var diagnostics = new LadderValidator(new LadderValidatorOptions { ReportAlwaysOnRungs = false }).Validate(program);

        Assert.Empty(diagnostics);
    }

    // ---- 4. timer/counter pins (LadderIrSchema.InstanceMembers) ---------------------------------

    [Fact]
    public void TimerWithoutInstanceName_ReportsLdr130()
    {
        var program = Prog(Net([No("C1"), new TimerOn { Id = "T1", Preset = "T#3s", Instance = "  " }],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "T1")));

        var diagnostic = Single(Validate(program), LadderValidator.MissingInstanceName);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("T1", diagnostic.ElementId);
        Assert.Contains("Q, ET", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CounterWithoutPreset_ReportsLdr131()
    {
        var program = Prog(Net([No("C1"), new CounterUp { Id = "CN1", Instance = "Cnt1", Preset = "" }],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "CN1")));

        var diagnostic = Single(Validate(program), LadderValidator.MissingPreset);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("CN1", diagnostic.ElementId);
    }

    [Fact]
    public void ArmNotDeclaredForThatKind_ReportsLdr132()
    {
        // A TON exposes Q and ET; CV belongs to counters.
        var program = Prog(
            NetWithId("N1", [No("C1"), new TimerOn { Id = "T1", Preset = "T#3s", Instance = "Ton1" }],
                Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "T1")),
            NetWithId("N2", [No("C2", "Ton1.CV"), Coil("K1")],
                Wire(LadderNetwork.LeftRailId, "C2"), Wire("C2", "K1")));

        var diagnostic = Single(Validate(program), LadderValidator.UnknownInstanceArm);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("C2", diagnostic.ElementId);
        Assert.Contains("Ton1.CV", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ArmOfAnUndeclaredInstance_ReportsLdr133()
    {
        var program = Prog(Net([No("C1", "T9.Q"), Coil("K1")],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1")));

        var diagnostic = Single(Validate(program), LadderValidator.UndeclaredInstance);

        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("C1", diagnostic.ElementId);
    }

    [Fact]
    public void UndeclaredInstance_IsSuppressedByOption()
    {
        var program = Prog(Net([No("C1", "T9.Q"), Coil("K1")],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1")));

        var diagnostics = new LadderValidator(new LadderValidatorOptions { ReportUnknownInstanceArms = false }).Validate(program);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void DuplicateInstanceName_ReportsLdr134()
    {
        var program = Prog(Net([No("C1"),
                new TimerOn { Id = "T1", Preset = "T#1s", Instance = "Ton1" },
                new TimerOff { Id = "T2", Preset = "T#2s", Instance = "Ton1" }],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "T1"), Wire("C1", "T2")));

        var diagnostic = Single(Validate(program), LadderValidator.DuplicateInstanceName);

        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("T2", diagnostic.ElementId);
    }

    // ---- 5. branches ----------------------------------------------------------------------------

    [Fact]
    public void OpenBranch_ReportsLdr140()
    {
        // C1 forks into K1 (a sink) and into C2, whose Out feeds nothing at all.
        var program = Prog(Net([No("C1"), Coil("K1"), No("C2")],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1"), Wire("C1", "C2")));

        var diagnostics = Validate(program);
        var diagnostic = Single(diagnostics, LadderValidator.BranchWithoutExit);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("C1", diagnostic.ElementId);
        Assert.Contains("C2", diagnostic.Message, StringComparison.Ordinal);
        Assert.Single(diagnostics, d => d.Code == LadderValidator.DanglingOutPort);
    }

    [Fact]
    public void ParallelCoils_AreNotABranchWithoutExit()
    {
        // Legitimate ladder: one condition driving two outputs.
        var program = Prog(Net([No("C1"), Coil("K1"), Coil("K2")],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1"), Wire("C1", "K2")));

        Assert.Empty(Validate(program));
    }

    [Fact]
    public void PowerFlowCycle_ReportsLdr141()
    {
        var program = Prog(Net([No("C1"), No("C2")],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "C2"), Wire("C2", "C1")));

        var diagnostic = Single(Validate(program), LadderValidator.PowerFlowCycle);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("C1 -> C2 -> C1", diagnostic.Message, StringComparison.Ordinal);
    }

    // ---- 6. rails and ids -----------------------------------------------------------------------

    [Fact]
    public void MissingRightRail_ReportsLdr150()
    {
        var network = new LadderNetwork("N1", null, null,
            [PowerRailLeft.Create(), No("C1"), Coil("K1")],
            [Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1")], []);

        var diagnostic = Single(Validate(Prog(network)), LadderValidator.RailLayout);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("right power rail", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateElementId_ReportsLdr151()
    {
        var program = Prog(Net([No("C1"), No("C1"), Coil("K1")],
            Wire(LadderNetwork.LeftRailId, "C1"), Wire("C1", "K1")));

        var diagnostic = Single(Validate(program), LadderValidator.DuplicateElementId);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("C1", diagnostic.ElementId);
    }

    [Fact]
    public void UnpoweredNetwork_ReportsLdr152()
    {
        var program = Prog(Net([No("C1"), Coil("K1")], Wire("C1", "K1")));

        var diagnostics = Validate(program);

        Assert.Contains(diagnostics, d => d.Code == LadderValidator.UnpoweredNetwork);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostics.Single(d => d.Code == LadderValidator.UnpoweredNetwork).Severity);
    }

    // ---- helpers exposed for other pipeline stages ----------------------------------------------

    [Fact]
    public void ReferencedVariables_CoversEveryOperandKind()
    {
        Assert.Equal(["Run"], LadderValidator.ReferencedVariables(Coil("K1", "Run")));
        Assert.Equal(["A", "B"], LadderValidator.ReferencedVariables(new Compare { Id = "CMP", Operator = "GT", OperandA = "A", OperandB = "B" }));
        Assert.Equal(["T#1s"], LadderValidator.ReferencedVariables(new TimerOn { Id = "T", Preset = "T#1s", Instance = "Ton1" }));
        // FunctionBlockCall arguments come from a dictionary, so compare them order-independently.
        var fbReferences = LadderValidator.ReferencedVariables(
            new FunctionBlockCall { Id = "FB", BlockType = "RS", Instance = "Rs1", Arguments = new Dictionary<string, string> { ["Set"] = "S", ["Reset1"] = "R" } });
        Assert.Equal(["R", "S"], fbReferences.OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void InstanceAndPresetHelpers_OnlyRecogniseTimersAndCounters()
    {
        Assert.Equal("Ton1", LadderValidator.InstanceOf(new TimerOn { Id = "T", Preset = "T#1s", Instance = "Ton1" }));
        Assert.Equal("5", LadderValidator.PresetOf(new CounterUp { Id = "C", Instance = "Cnt1", Preset = "5" }));
        Assert.Null(LadderValidator.InstanceOf(Coil("K1")));
        Assert.Null(LadderValidator.PresetOf(Coil("K1")));
        Assert.Null(LadderValidator.CoilAddressOf(No("C1")));
        Assert.True(LadderValidator.IsCoil(new SetCoil { Id = "S", Variable = "L" }));
    }
}
