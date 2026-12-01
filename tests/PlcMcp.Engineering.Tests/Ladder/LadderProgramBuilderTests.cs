using System.Text.Json;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Ladder.Builder;
using PlcMcp.Engineering.Models;
using Xunit;

namespace PlcMcp.Engineering.Tests.Ladder;

/// <summary>
/// <see cref="LadderProgramBuilder"/>: the produced programs must satisfy the IR invariants (rails, port rules, fed
/// terminals), the cursor/branch wiring must be predictable, and illegal edges must be reported as diagnostics
/// (<c>LDRB-xxx</c>) instead of being silently added or dropped.
/// </summary>
public class LadderProgramBuilderTests
{
    private static void AssertInvariants(LadderProgram program)
    {
        var diagnostics = LadderIrInvariants.Validate(program);
        Assert.True(diagnostics.Count == 0,
            "IR invariant violations:" + Environment.NewLine +
            string.Join(Environment.NewLine, diagnostics.Select(d => $"{d.Code} ({d.NetworkId}/{d.ElementId}): {d.Message}")));
    }

    private static LadderElement Element(LadderProgram program, string id)
        => program.Networks.SelectMany(n => n.Elements).Single(e => e.Id == id);

    // ---- shape of the produced program ---------------------------------------------------------

    [Fact]
    public void SeriesChain_IsWiredFromLeftRailToCoil()
    {
        var program = LadderProgramBuilder
            .Create("P1", "Series")
            .AddNetwork("N1", "Start/stop")
            .WithLeftRail()
            .AddContact("C1", "Start")
            .AddContact("C2", "Stop", ContactForm.NormallyClosed)
            .AddCoil("K1", "Run")
            .Build();

        AssertInvariants(program);

        var network = Assert.Single(program.Networks);
        Assert.Equal("P1", program.ProgramId);
        Assert.Equal("Series", program.Title);
        Assert.Equal(LadderIrSchema.Version, program.SchemaVersion);
        Assert.Equal(["RAIL_L", "C1", "C2", "K1", "RAIL_R"], network.Elements.Select(e => e.Id));
        Assert.Equal(
            [
                new LadderConnection("RAIL_L", "Out", "C1", "In"),
                new LadderConnection("C1", "Out", "C2", "In"),
                new LadderConnection("C2", "Out", "K1", "In")
            ],
            network.Connections);
        Assert.Equal("Start AND NOT Stop", LadderConditionText.ToText(Assert.Single(LadderConditionGraph.ReduceAll(network)).Reduction.Condition));
    }

    [Fact]
    public void EveryNetwork_GetsBothRailsWithStableIds()
    {
        var program = LadderProgramBuilder
            .Create("P1")
            .AddNetwork("N1")
            .WithLeftRail()
            .AddContact("C1", "A")
            .AddCoil("K1", "Out1")
            .AddNetwork("N2")
            .WithLeftRail()
            .AddContact("C1", "B")
            .AddCoil("K1", "Out2")
            .Build();

        AssertInvariants(program);
        Assert.Equal(["N1", "N2"], program.Networks.Select(n => n.Id));
        foreach (var network in program.Networks)
        {
            Assert.Single(network.Elements.OfType<PowerRailLeft>());
            Assert.Single(network.Elements.OfType<PowerRailRight>());
            Assert.Equal(LadderNetwork.LeftRailId, network.Elements[0].Id);
            Assert.Equal(LadderNetwork.RightRailId, network.Elements[^1].Id);
            // Element ids are only unique inside a network: two networks may both use C1/K1.
            Assert.Equal(2, network.Elements.Count(e => e.Id is "C1" or "K1"));
        }
    }

    [Fact]
    public void TerminalElements_NeverGetAnOutgoingEdge()
    {
        var program = LadderProgramBuilder
            .Create("P1")
            .AddNetwork("N1")
            .WithLeftRail()
            .AddContact("C1", "Enable")
            .AddTimer("T1", "Ton1", "T#3s")
            .AddNetwork("N2")
            .WithLeftRail()
            .AddContact("C2", "Enable")
            .AddCounter("N1", "Cnt1", "5", CounterForm.Up)
            .Build();

        AssertInvariants(program);

        foreach (var network in program.Networks)
            foreach (var terminal in network.Elements.Where(e => e is TimerOn or CounterUp))
            {
                Assert.True(LadderIrSchema.HasInPort(terminal));
                Assert.False(LadderIrSchema.HasOutPort(terminal));
                Assert.DoesNotContain(network.Connections, c => c.FromElementId == terminal.Id);
            }
    }

    [Fact]
    public void RungComment_IsNotWiredAndKeepsTheCursor()
    {
        var program = LadderProgramBuilder
            .Create("P1")
            .AddNetwork("N1")
            .WithLeftRail()
            .AddRungComment("CM1", "note")
            .AddCoil("K1", "Run")
            .Build();

        AssertInvariants(program);
        var network = Assert.Single(program.Networks);
        Assert.IsType<RungComment>(Element(program, "CM1"));
        Assert.DoesNotContain(network.Connections, c => c.FromElementId == "CM1" || c.ToElementId == "CM1");
        // The comment did not move the cursor: the coil is still fed from the rail.
        Assert.Contains(new LadderConnection("RAIL_L", "Out", "K1", "In"), network.Connections);
    }

    // ---- parallel branches ---------------------------------------------------------------------

    [Fact]
    public void ParallelBranch_ForksFromTheCursorAndJoinsAtTheNextElement()
    {
        var program = LadderProgramBuilder
            .Create("P1")
            .AddNetwork("N1")
            .WithLeftRail()
            .BeginBranch()
            .AddContact("C1", "Start")
            .AddContact("C2", "Stop", ContactForm.NormallyClosed)
            .EndBranch()
            .BeginBranch()
            .AddContact("C3", "Run")
            .EndBranch()
            .AddCoil("K1", "Run")
            .Build();

        AssertInvariants(program);

        var network = Assert.Single(program.Networks);
        Assert.Equal(
            [
                new LadderConnection("RAIL_L", "Out", "C1", "In"),
                new LadderConnection("C1", "Out", "C2", "In"),
                new LadderConnection("RAIL_L", "Out", "C3", "In"),
                new LadderConnection("C2", "Out", "K1", "In"),
                new LadderConnection("C3", "Out", "K1", "In")
            ],
            network.Connections);

        var reduction = Assert.Single(LadderConditionGraph.ReduceAll(network));
        Assert.Equal("K1", reduction.Terminal.Id);
        Assert.Empty(reduction.Reduction.Diagnostics);
        Assert.Equal("(Start AND NOT Stop) OR Run", LadderConditionText.ToText(reduction.Reduction.Condition));
    }

    [Fact]
    public void ThreeParallelPaths_JoinIntoOneOrCondition()
    {
        var program = LadderProgramBuilder
            .Create("P1")
            .AddNetwork("N1")
            .WithLeftRail()
            .BeginBranch().AddContact("C1", "A").EndBranch()
            .BeginBranch().AddContact("C2", "B").EndBranch()
            .BeginBranch().AddContact("C3", "C").EndBranch()
            .AddCoil("K1", "Run")
            .Build();

        AssertInvariants(program);

        var network = Assert.Single(program.Networks);
        Assert.Equal(3, network.Connections.Count(c => c.ToElementId == "K1"));
        Assert.Equal("A OR B OR C", LadderConditionText.ToText(Assert.Single(LadderConditionGraph.ReduceAll(network)).Reduction.Condition));
    }

    [Fact]
    public void BranchWithoutEndBranch_IsRejectedByBuild()
    {
        var builder = LadderProgramBuilder.Create("P1").AddNetwork("N1").WithLeftRail().BeginBranch().AddContact("C1", "A");

        Assert.Throws<LadderBuilderException>(() => builder.Build());
    }

    [Fact]
    public void EndBranchWithoutBeginBranch_Throws()
    {
        var builder = LadderProgramBuilder.Create("P1").AddNetwork("N1").WithLeftRail();

        Assert.Throws<LadderBuilderException>(() => builder.EndBranch());
    }

    [Fact]
    public void ReanchoringInsideAnOpenBranch_Throws()
    {
        var builder = LadderProgramBuilder.Create("P1").AddNetwork("N1").WithLeftRail().BeginBranch().AddContact("C1", "A");

        Assert.Throws<LadderBuilderException>(() => builder.WithLeftRail());
        Assert.Throws<LadderBuilderException>(() => builder.AddNetwork("N2"));
        Assert.Throws<LadderBuilderException>(() => builder.At("C1"));
    }

    [Fact]
    public void ClosedBranchGroupWithoutJoin_ReportsLdrb006Warning()
    {
        var builder = LadderProgramBuilder
            .Create("P1")
            .AddNetwork("N1")
            .WithLeftRail()
            .BeginBranch()
            .AddContact("C1", "A")
            .EndBranch();

        var program = builder.Build();

        var diagnostic = Assert.Single(builder.Diagnostics);
        Assert.Equal(LadderBuilderDiagnosticCodes.BranchGroupWithoutJoin, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("N1", diagnostic.NetworkId);
        // The dangling path is a warning, not an error: the program is still produced.
        Assert.Equal("P1", program.ProgramId);
        Assert.Contains(LadderIrInvariants.Validate(program), d => d.Code == LadderBuilderDiagnosticCodes.DanglingOutPort);
    }

    // ---- edge diagnostics ----------------------------------------------------------------------

    [Fact]
    public void Edge_ToUnknownElement_ReportsLdrb001AndIsNotAdded()
    {
        var builder = LadderProgramBuilder
            .Create("P1")
            .AddNetwork("N1")
            .WithLeftRail()
            .AddContact("C1", "A");

        builder.AddEdge("RAIL_L", "GHOST");

        var diagnostic = Assert.Single(builder.Diagnostics);
        Assert.Equal(LadderBuilderDiagnosticCodes.UnknownEndpoint, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("GHOST", diagnostic.ElementId);
        Assert.Equal("N1", diagnostic.NetworkId);
        Assert.DoesNotContain(builder.Build().Networks[0].Connections, c => c.ToElementId == "GHOST");
    }

    [Fact]
    public void Edge_WithIllegalPortNames_ReportsLdrb002()
    {
        var builder = LadderProgramBuilder
            .Create("P1")
            .AddNetwork("N1")
            .WithLeftRail()
            .AddContact("C1", "A")
            .AddTimer("T1", "Ton1", "T#1s");

        builder.AddEdge("C1", LadderElement.InPort, "T1", LadderElement.InPort);

        var diagnostic = Assert.Single(builder.Diagnostics);
        Assert.Equal(LadderBuilderDiagnosticCodes.PortNameInvalid, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public void Edge_FromTimerReportsLdrb003BecauseBlocksHaveNoOutPort()
    {
        var builder = LadderProgramBuilder
            .Create("P1")
            .AddNetwork("N1")
            .WithLeftRail()
            .AddContact("C1", "Enable")
            .AddTimer("T1", "Ton1", "T#3s");

        builder.AddEdge("T1", "C1");

        var diagnostic = Assert.Single(builder.Diagnostics);
        Assert.Equal(LadderBuilderDiagnosticCodes.PortNotOwnedByElement, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("T1", diagnostic.ElementId);
        Assert.Contains("no 'Out' port", diagnostic.Message);
    }

    [Fact]
    public void Edge_IntoTheLeftRailReportsLdrb003()
    {
        var builder = LadderProgramBuilder.Create("P1").AddNetwork("N1").WithLeftRail().AddContact("C1", "A");

        builder.AddEdge("C1", LadderNetwork.LeftRailId);

        Assert.Equal(LadderBuilderDiagnosticCodes.PortNotOwnedByElement, Assert.Single(builder.Diagnostics).Code);
    }

    [Fact]
    public void Edge_DuplicateIsIgnoredWithLdrb004Warning()
    {
        var builder = LadderProgramBuilder.Create("P1").AddNetwork("N1").WithLeftRail().AddContact("C1", "A");

        builder.AddEdge(LadderNetwork.LeftRailId, "C1");

        var diagnostic = Assert.Single(builder.Diagnostics);
        Assert.Equal(LadderBuilderDiagnosticCodes.DuplicateEdge, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Single(builder.Build().Networks[0].Connections);
    }

    [Fact]
    public void Edge_FromAnElementToItselfReportsLdrb005()
    {
        var builder = LadderProgramBuilder.Create("P1").AddNetwork("N1").WithLeftRail().AddContact("C1", "A");

        builder.AddEdge("C1", "C1");

        Assert.Equal(LadderBuilderDiagnosticCodes.SelfReference, Assert.Single(builder.Diagnostics).Code);
    }

    [Fact]
    public void Edge_ValidExplicitEdgeIsAddedWithoutDiagnostics()
    {
        var builder = LadderProgramBuilder
            .Create("P1")
            .AddNetwork("N1")
            .WithLeftRail()
            .AddContact("C1", "A")
            .AddContact("C2", "B")
            .AddCoil("K1", "Run");

        builder.AddEdge("C1", "K1"); // explicit second path into the coil

        Assert.Empty(builder.Diagnostics);
        var program = builder.Build();
        Assert.Contains(new LadderConnection("C1", "Out", "K1", "In"), program.Networks[0].Connections);
        AssertInvariants(program);
    }

    // ---- API misuse ----------------------------------------------------------------------------

    [Fact]
    public void DuplicateElementId_Throws()
    {
        var builder = LadderProgramBuilder.Create("P1").AddNetwork("N1").WithLeftRail().AddContact("C1", "A");

        Assert.Throws<LadderBuilderException>(() => builder.AddCoil("C1", "Run"));
    }

    [Fact]
    public void MissingText_Throws()
    {
        var builder = LadderProgramBuilder.Create("P1").AddNetwork("N1").WithLeftRail();

        Assert.Throws<LadderBuilderException>(() => builder.AddContact("C1", " "));
        Assert.Throws<LadderBuilderException>(() => builder.AddCoil("K1", ""));
        Assert.Throws<LadderBuilderException>(() => builder.AddTimer("T1", "Ton1", ""));
        Assert.Throws<LadderBuilderException>(() => builder.AddRungComment("CM1", ""));
        Assert.Empty(builder.Diagnostics);
    }

    [Fact]
    public void At_FeedsSeveralTerminalsFromOneContact()
    {
        var program = LadderProgramBuilder
            .Create("P1")
            .AddNetwork("N1")
            .WithLeftRail()
            .AddContact("C1", "Cnt1.Q")
            .AddCoil("K1", "Done")
            .At("C1")
            .AddCoil("K2", "Reset")
            .Build();

        AssertInvariants(program);
        var network = Assert.Single(program.Networks);
        Assert.Equal(2, network.Connections.Count(c => c.FromElementId == "C1"));
        var reductions = LadderConditionGraph.ReduceAll(network);
        Assert.Equal(["K1", "K2"], reductions.Select(r => r.Terminal.Id));
        Assert.All(reductions, r => Assert.Equal("Cnt1.Q", LadderConditionText.ToText(r.Reduction.Condition)));
    }

    [Fact]
    public void At_RejectsElementsWithoutAnOutPort()
    {
        var builder = LadderProgramBuilder.Create("P1").AddNetwork("N1").WithLeftRail().AddContact("C1", "A").AddCoil("K1", "Run");

        var exception = Assert.Throws<LadderBuilderException>(() => builder.At("K1"));
        Assert.Contains("no 'Out' port", exception.Message);
        Assert.Throws<LadderBuilderException>(() => builder.At("UNKNOWN"));
    }

    [Fact]
    public void ElementAddedAfterATerminal_StartsANewRungFromTheRail()
    {
        var program = LadderProgramBuilder
            .Create("P1")
            .AddNetwork("N1")
            .WithLeftRail()
            .AddContact("C1", "A")
            .AddCoil("K1", "Out1")
            .AddContact("C2", "B")
            .AddCoil("K2", "Out2")
            .Build();

        AssertInvariants(program);
        var network = Assert.Single(program.Networks);
        Assert.Contains(new LadderConnection("RAIL_L", "Out", "C2", "In"), network.Connections);
        Assert.Equal(["A", "B"], LadderConditionGraph.ReduceAll(network).Select(r => LadderConditionText.ToText(r.Reduction.Condition)));
    }

    [Fact]
    public void Build_IsStableAndRoundTripsThroughJson()
    {
        var program = LadderProgramBuilder
            .Create("P1", "Round trip")
            .AddNetwork("N1", "net", "comment", new[] { "R1", "R2" })
            .WithLeftRail()
            .AddContact("C1", "A", ContactForm.RisingEdge, "rising", new[] { "R1" })
            .AddCompare("CMP1", "GT", "Cnt1.CV", "3")
            .AddMove("MV1", "1", "Done")
            .Build();

        AssertInvariants(program);
        Assert.Equal(["R1", "R2"], program.Networks[0].SourceRequirementIds);
        Assert.Equal(["R1"], Element(program, "C1").SourceRequirementIds);

        var json = JsonSerializer.Serialize(program, LadderIrSchema.JsonOptions);
        var back = JsonSerializer.Deserialize<LadderProgram>(json, LadderIrSchema.JsonOptions);
        Assert.NotNull(back);
        Assert.Equal(json, JsonSerializer.Serialize(back!, LadderIrSchema.JsonOptions));
        AssertInvariants(back!);
    }

    // ---- invariant checker ---------------------------------------------------------------------

    [Fact]
    public void Invariants_ReportMissingRightRailIllegalEdgeAndUnfedTerminal()
    {
        var broken = new LadderProgram("P1", null,
            [
                new LadderNetwork("N1", null, null,
                    [
                        PowerRailLeft.Create(),
                        new NormallyOpenContact { Id = "C1", Variable = "A" },
                        new OutputCoil { Id = "K1", Variable = "Run" }
                    ],
                    [
                        new LadderConnection(LadderNetwork.LeftRailId, "Out", "C1", "In"),
                        new LadderConnection("C1", "Out", "GHOST", "In")
                    ],
                    [])
            ]);

        var diagnostics = LadderIrInvariants.Validate(broken);

        Assert.Contains(diagnostics, d => d.Code == LadderBuilderDiagnosticCodes.RailMissingOrInvalid);
        Assert.Contains(diagnostics, d => d.Code == LadderBuilderDiagnosticCodes.ConnectionEndpointMissing);
        Assert.Contains(diagnostics, d => d.Code == LadderBuilderDiagnosticCodes.TerminalNotFed && d.ElementId == "K1");
        Assert.False(LadderIrInvariants.IsValid(broken));
    }

    [Fact]
    public void Invariants_ReportProgramWithoutNetworks()
    {
        var empty = new LadderProgram("P1", null, []);

        Assert.Equal(LadderBuilderDiagnosticCodes.EmptyProgram, Assert.Single(LadderIrInvariants.Validate(empty)).Code);
        Assert.False(LadderIrInvariants.IsValid(empty));
    }

    [Fact]
    public void Invariants_ReportPortRuleViolationWrittenByHand()
    {
        var illegal = new LadderProgram("P1", null,
            [
                new LadderNetwork("N1", null, null,
                    [
                        PowerRailLeft.Create(),
                        new NormallyOpenContact { Id = "C1", Variable = "A" },
                        new TimerOn { Id = "T1", Instance = "Ton1", Preset = "T#1s" },
                        PowerRailRight.Create()
                    ],
                    [
                        new LadderConnection(LadderNetwork.LeftRailId, "Out", "C1", "In"),
                        new LadderConnection("C1", "Out", "T1", "In"),
                        // the timer block has no Out pin
                        new LadderConnection("T1", "Out", LadderNetwork.RightRailId, "In"),
                        // the right rail is never wired
                        new LadderConnection("C1", "Out", LadderNetwork.RightRailId, "In")
                    ],
                    [])
            ]);

        var diagnostics = LadderIrInvariants.Validate(illegal);

        Assert.Contains(diagnostics, d => d.Code == LadderBuilderDiagnosticCodes.ConnectionPortNotOwned && d.ElementId == "T1");
        Assert.Contains(diagnostics, d => d.Code == LadderBuilderDiagnosticCodes.RightRailConnected);
    }
}
