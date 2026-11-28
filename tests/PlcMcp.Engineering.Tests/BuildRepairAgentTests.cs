using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Tests;

public sealed class BuildRepairAgentTests
{
    [Fact]
    public async Task BuildsOnceWhenInitialProgramPassesChecks()
    {
        int buildCalls = 0;
        int repairCalls = 0;
        int staticCalls = 0;
        var agent = new BuildRepairAgent(
            (program, _) =>
            {
                buildCalls++;
                Assert.Equal("MAIN", program.ProgramId);
                return Task.FromResult(new BuildRepairCompilationResult(true, Array.Empty<BuildRepairDiagnostic>()));
            },
            (_, _, _, _) =>
            {
                repairCalls++;
                return Task.FromResult<BuildRepairProposal?>(null);
            },
            (_, _) =>
            {
                staticCalls++;
                return Task.FromResult<IReadOnlyList<EngineeringDiagnostic>>(Array.Empty<EngineeringDiagnostic>());
            });

        BuildRepairResult result = await agent.RunAsync(ValidProgram());

        Assert.True(result.Succeeded);
        Assert.Equal(BuildRepairStopReason.BuildSucceeded, result.StopReason);
        Assert.Equal(1, buildCalls);
        Assert.Equal(0, repairCalls);
        Assert.Equal(1, staticCalls);
        Assert.Equal(1, result.BuildAttempts);
        Assert.Empty(result.Diffs);
    }

    [Fact]
    public async Task AppliesValidatedNonSemanticRepairAndReturnsReviewableDiff()
    {
        int buildCalls = 0;
        int staticCalls = 0;
        var original = ValidProgram();
        var repaired = new LadderProgram { ProgramId = "MAIN_FIXED", Networks = original.Networks };
        var agent = new BuildRepairAgent(
            (_, _) =>
            {
                buildCalls++;
                return Task.FromResult(buildCalls == 1
                    ? FailedBuild("E_SYNTAX", actionable: true)
                    : new BuildRepairCompilationResult(true, Array.Empty<BuildRepairDiagnostic>()));
            },
            (current, diagnostics, round, _) =>
            {
                Assert.Same(original, current);
                Assert.Equal(1, round);
                Assert.Contains(diagnostics, diagnostic => diagnostic.Code == "E_SYNTAX");
                return Task.FromResult<BuildRepairProposal?>(new(repaired, "Fix missing terminator", IsSemanticChange: false));
            },
            (_, _) =>
            {
                staticCalls++;
                return Task.FromResult<IReadOnlyList<EngineeringDiagnostic>>(Array.Empty<EngineeringDiagnostic>());
            });

        BuildRepairResult result = await agent.RunAsync(original);

        Assert.True(result.Succeeded);
        Assert.Equal("MAIN_FIXED", result.Program.ProgramId);
        Assert.Equal(2, result.BuildAttempts);
        Assert.Equal(1, result.RepairRounds);
        Assert.Equal(2, staticCalls); // initial and repaired-candidate checks; builds do not change IR.
        var diff = Assert.Single(result.Diffs);
        Assert.True(diff.Applied);
        Assert.True(diff.ValidationPassed);
        Assert.False(diff.ApprovalRequired);
        Assert.Contains("--- before/program.json", diff.DiffText, StringComparison.Ordinal);
        Assert.Contains("+++ after/program.json", diff.DiffText, StringComparison.Ordinal);
        Assert.Contains("MAIN", diff.BeforeJson, StringComparison.Ordinal);
        Assert.Contains("MAIN_FIXED", diff.AfterJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SemanticRepairStopsForApprovalByDefaultAndLeavesProgramUnchanged()
    {
        int buildCalls = 0;
        var original = ValidProgram();
        var candidate = new LadderProgram { ProgramId = "MAIN_WITH_LOGIC_CHANGE" };
        var agent = new BuildRepairAgent(
            (_, _) =>
            {
                buildCalls++;
                return Task.FromResult(FailedBuild("E_LOGIC", actionable: true));
            },
            (_, _, _, _) => Task.FromResult<BuildRepairProposal?>(new(candidate, "Change permissive behavior", IsSemanticChange: true)),
            (_, _) => Task.FromResult<IReadOnlyList<EngineeringDiagnostic>>(Array.Empty<EngineeringDiagnostic>()));

        BuildRepairResult result = await agent.RunAsync(original);

        Assert.False(result.Succeeded);
        Assert.Same(original, result.Program);
        Assert.Equal(BuildRepairStopReason.EngineerApprovalRequired, result.StopReason);
        Assert.Equal(1, buildCalls);
        var diff = Assert.Single(result.Diffs);
        Assert.True(diff.IsSemanticChange);
        Assert.True(diff.ApprovalRequired);
        Assert.True(diff.ValidationPassed);
        Assert.False(diff.Applied);
    }

    [Fact]
    public async Task AgentDetectsLogicChangeEvenWhenRepairProviderMarksItNonSemantic()
    {
        static LadderProgram WithRail(LadderElementKind kind) => new()
        {
            ProgramId = "MAIN",
            Networks = new[]
            {
                new LadderNetwork
                {
                    Id = "N1",
                    Nodes = new[] { new LadderNode { Id = "rail", Kind = kind } }
                }
            }
        };

        LadderProgram original = WithRail(LadderElementKind.PowerRailLeft);
        LadderProgram changed = WithRail(LadderElementKind.PowerRailRight);
        var agent = new BuildRepairAgent(
            (_, _) => Task.FromResult(FailedBuild("E_LOGIC", actionable: true)),
            (_, _, _, _) => Task.FromResult<BuildRepairProposal?>(new(changed, "Change rail behavior", IsSemanticChange: false)),
            (_, _) => Task.FromResult<IReadOnlyList<EngineeringDiagnostic>>(Array.Empty<EngineeringDiagnostic>()));

        BuildRepairResult result = await agent.RunAsync(original);

        Assert.False(result.Succeeded);
        Assert.Same(original, result.Program);
        Assert.Equal(BuildRepairStopReason.EngineerApprovalRequired, result.StopReason);
        var diff = Assert.Single(result.Diffs);
        Assert.True(diff.IsSemanticChange);
        Assert.True(diff.ApprovalRequired);
        Assert.True(diff.ValidationPassed);
        Assert.False(diff.Applied);
    }

    [Fact]
    public async Task AppliesSemanticRepairOnlyAfterExplicitApproval()
    {
        int buildCalls = 0;
        int approvalCalls = 0;
        var original = ValidProgram();
        var candidate = new LadderProgram { ProgramId = "MAIN_APPROVED" };
        var agent = new BuildRepairAgent(
            (_, _) =>
            {
                buildCalls++;
                return Task.FromResult(buildCalls == 1
                    ? FailedBuild("E_SEMANTIC", actionable: true)
                    : new BuildRepairCompilationResult(true, Array.Empty<BuildRepairDiagnostic>()));
            },
            (_, _, _, _) => Task.FromResult<BuildRepairProposal?>(new(candidate, "Reviewed behavior change", IsSemanticChange: true)),
            (_, _) => Task.FromResult<IReadOnlyList<EngineeringDiagnostic>>(Array.Empty<EngineeringDiagnostic>()),
            approve: (_, diff, _) =>
            {
                approvalCalls++;
                Assert.True(diff.ValidationPassed);
                Assert.False(diff.Applied);
                return Task.FromResult(true);
            });

        BuildRepairResult result = await agent.RunAsync(original);

        Assert.True(result.Succeeded);
        Assert.Equal("MAIN_APPROVED", result.Program.ProgramId);
        Assert.Equal(1, approvalCalls);
        Assert.Equal(2, buildCalls);
        Assert.True(Assert.Single(result.Diffs).Applied);
    }

    [Fact]
    public async Task InvalidRepairIsRejectedBeforeApprovalOrSecondBuild()
    {
        int buildCalls = 0;
        int approvalCalls = 0;
        var original = ValidProgram();
        var invalidCandidate = new LadderProgram { ProgramId = string.Empty };
        var agent = new BuildRepairAgent(
            (_, _) =>
            {
                buildCalls++;
                return Task.FromResult(FailedBuild("E_REPAIR", actionable: true));
            },
            (_, _, _, _) => Task.FromResult<BuildRepairProposal?>(new(invalidCandidate, "Invalid candidate", IsSemanticChange: true)),
            (_, _) => Task.FromResult<IReadOnlyList<EngineeringDiagnostic>>(Array.Empty<EngineeringDiagnostic>()),
            approve: (_, _, _) =>
            {
                approvalCalls++;
                return Task.FromResult(true);
            });

        BuildRepairResult result = await agent.RunAsync(original);

        Assert.False(result.Succeeded);
        Assert.Same(original, result.Program);
        Assert.Equal(BuildRepairStopReason.RepairedProgramValidationFailed, result.StopReason);
        Assert.Equal(1, buildCalls);
        Assert.Equal(0, approvalCalls);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "E_REQUIRED");
    }

    [Fact]
    public async Task EnforcesThreeRepairRoundsThenStops()
    {
        int buildCalls = 0;
        int repairCalls = 0;
        int staticCalls = 0;
        var program = ValidProgram();
        var agent = new BuildRepairAgent(
            (_, _) =>
            {
                buildCalls++;
                return Task.FromResult(FailedBuild("E_RETRY", actionable: true));
            },
            (current, _, round, _) =>
            {
                repairCalls++;
                Assert.Same(program, current);
                Assert.InRange(round, 1, 3);
                return Task.FromResult<BuildRepairProposal?>(new(program, "No-op candidate", IsSemanticChange: false));
            },
            (_, _) =>
            {
                staticCalls++;
                return Task.FromResult<IReadOnlyList<EngineeringDiagnostic>>(Array.Empty<EngineeringDiagnostic>());
            });

        BuildRepairResult result = await agent.RunAsync(program);

        Assert.False(result.Succeeded);
        Assert.Equal(BuildRepairStopReason.MaximumRepairRoundsReached, result.StopReason);
        Assert.Equal(4, buildCalls); // one initial build plus at most three repair rounds.
        Assert.Equal(3, repairCalls);
        Assert.Equal(4, staticCalls);
        Assert.Equal(3, result.RepairRounds);
    }

    [Fact]
    public async Task StaticAnalysisErrorsPreventBuildAndRejectRepairCandidate()
    {
        int buildCalls = 0;
        int repairCalls = 0;
        var fatal = new EngineeringDiagnostic("STATIC_FATAL", "Static rule failed.", "program");
        var agent = new BuildRepairAgent(
            (_, _) =>
            {
                buildCalls++;
                return Task.FromResult(FailedBuild("E_BUILD", actionable: true));
            },
            (_, _, _, _) =>
            {
                repairCalls++;
                return Task.FromResult<BuildRepairProposal?>(new(ValidProgram(), "Candidate", IsSemanticChange: false));
            },
            (_, _) => Task.FromResult<IReadOnlyList<EngineeringDiagnostic>>(new[] { fatal }));

        BuildRepairResult result = await agent.RunAsync(ValidProgram());

        Assert.False(result.Succeeded);
        Assert.Equal(BuildRepairStopReason.StaticAnalysisFailed, result.StopReason);
        Assert.Equal(0, buildCalls);
        Assert.Equal(0, repairCalls);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "STATIC_FATAL");
    }

    [Fact]
    public void RejectsRepairRoundLimitsAboveThree()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BuildRepairAgent(
            (_, _) => Task.FromResult(new BuildRepairCompilationResult(true, Array.Empty<BuildRepairDiagnostic>())),
            (_, _, _, _) => Task.FromResult<BuildRepairProposal?>(null),
            (_, _) => Task.FromResult<IReadOnlyList<EngineeringDiagnostic>>(Array.Empty<EngineeringDiagnostic>()),
            options: new BuildRepairAgentOptions(MaxRepairRounds: 4)));
    }

    private static LadderProgram ValidProgram() => new()
    {
        ProgramId = "MAIN",
        Networks = Array.Empty<LadderNetwork>()
    };

    private static BuildRepairCompilationResult FailedBuild(string code, bool actionable)
        => new(false, new[]
        {
            new BuildRepairDiagnostic(
                "build", code, "Compiler rejected the candidate.",
                Severity: DiagnosticSeverity.Error,
                File: "MAIN.ld",
                Line: 10,
                Column: 2,
                Vendor: "Generic",
                IdeVersion: "test",
                IsActionable: actionable,
                RawDiagnostic: $"{code}: compiler rejected candidate")
        });
}
