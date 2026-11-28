using System.Text.Json;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;

namespace PlcMcp.Engineering.Generation;

/// <summary>Build and repair orchestration outcomes. This agent never launches a build tool itself.</summary>
public enum BuildRepairStopReason
{
    BuildSucceeded,
    InitialValidationFailed,
    StaticAnalysisFailed,
    NoActionableDiagnostics,
    NoRepairProposal,
    EngineerApprovalRequired,
    EngineerApprovalRejected,
    RepairedProgramValidationFailed,
    MaximumRepairRoundsReached,
    DiffBudgetExceeded
}

public sealed record BuildRepairAgentOptions(
    int MaxRepairRounds = 3,
    bool RequireEngineerApprovalForSemanticChanges = true,
    int MaxDiffChars = 262_144)
{
    public const int MaximumAllowedRepairRounds = 3;
    public const int MaximumAllowedDiffChars = 1_048_576;
}

/// <summary>
/// Normalized diagnostic record suitable for vendor compiler, static-analysis, and IR results.
/// Raw vendor text is retained only when the injected build delegate explicitly supplies it.
/// </summary>
public sealed record BuildRepairDiagnostic(
    string Stage,
    string Code,
    string Message,
    DiagnosticSeverity Severity = DiagnosticSeverity.Error,
    string? Path = null,
    string? File = null,
    int? Line = null,
    int? Column = null,
    string? Vendor = null,
    string? IdeVersion = null,
    string? SourceSnippet = null,
    string? SuggestedFix = null,
    bool IsActionable = false,
    string? RawDiagnostic = null);

public sealed record BuildRepairCompilationResult(
    bool Succeeded,
    IReadOnlyList<BuildRepairDiagnostic> Diagnostics);

/// <summary>
/// Candidate returned by an injected repair provider. A provider may conservatively mark a proposal
/// semantic, but the agent independently compares executable IR so a provider cannot waive approval
/// for a logic change by marking it non-semantic.
/// </summary>
public sealed record BuildRepairProposal(
    LadderProgram Candidate,
    string Summary,
    bool IsSemanticChange);

public sealed record BuildRepairAttempt(
    int BuildNumber,
    bool Succeeded,
    IReadOnlyList<BuildRepairDiagnostic> Diagnostics);

/// <summary>A bounded, reviewable before/after snapshot of one proposed repair.</summary>
public sealed record BuildRepairDiff(
    int RepairRound,
    string Summary,
    bool IsSemanticChange,
    string BeforeJson,
    string AfterJson,
    string DiffText,
    bool Applied,
    bool ValidationPassed,
    bool ApprovalRequired);

public sealed record BuildRepairResult(
    bool Succeeded,
    LadderProgram Program,
    int BuildAttempts,
    int RepairRounds,
    IReadOnlyList<BuildRepairAttempt> Attempts,
    IReadOnlyList<BuildRepairDiff> Diffs,
    IReadOnlyList<BuildRepairDiagnostic> Diagnostics,
    BuildRepairStopReason StopReason);

/// <summary>
/// Runs injected build, static-analysis, and repair delegates over a LadderProgram. It does not
/// execute shell commands, start an IDE, write files, or apply repairs to an external workspace.
/// IR and static checks must pass before every build attempt. Semantic repairs require explicit
/// engineer approval by default and every proposed change is returned as a bounded JSON diff.
/// </summary>
public sealed class BuildRepairAgent
{
    private readonly Func<LadderProgram, CancellationToken, Task<BuildRepairCompilationResult>> _build;
    private readonly Func<LadderProgram, IReadOnlyList<BuildRepairDiagnostic>, int, CancellationToken, Task<BuildRepairProposal?>> _repair;
    private readonly Func<LadderProgram, CancellationToken, Task<IReadOnlyList<EngineeringDiagnostic>>> _staticAnalysis;
    private readonly Func<BuildRepairProposal, BuildRepairDiff, CancellationToken, Task<bool>>? _approve;
    private readonly IReadOnlyList<EngineeringVariable>? _variables;
    private readonly BuildRepairAgentOptions _options;

    public BuildRepairAgent(
        Func<LadderProgram, CancellationToken, Task<BuildRepairCompilationResult>> build,
        Func<LadderProgram, IReadOnlyList<BuildRepairDiagnostic>, int, CancellationToken, Task<BuildRepairProposal?>> repair,
        Func<LadderProgram, CancellationToken, Task<IReadOnlyList<EngineeringDiagnostic>>> staticAnalysis,
        IReadOnlyList<EngineeringVariable>? variables = null,
        Func<BuildRepairProposal, BuildRepairDiff, CancellationToken, Task<bool>>? approve = null,
        BuildRepairAgentOptions? options = null)
    {
        _build = build ?? throw new ArgumentNullException(nameof(build));
        _repair = repair ?? throw new ArgumentNullException(nameof(repair));
        _staticAnalysis = staticAnalysis ?? throw new ArgumentNullException(nameof(staticAnalysis));
        _variables = variables;
        _approve = approve;
        _options = options ?? new BuildRepairAgentOptions();

        if (_options.MaxRepairRounds is < 0 or > BuildRepairAgentOptions.MaximumAllowedRepairRounds)
            throw new ArgumentOutOfRangeException(nameof(options), $"MaxRepairRounds must be within 0..{BuildRepairAgentOptions.MaximumAllowedRepairRounds}.");
        if (_options.MaxDiffChars is <= 0 or > BuildRepairAgentOptions.MaximumAllowedDiffChars)
            throw new ArgumentOutOfRangeException(nameof(options), $"MaxDiffChars must be within 1..{BuildRepairAgentOptions.MaximumAllowedDiffChars}.");
    }

    public async Task<BuildRepairResult> RunAsync(LadderProgram program, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(program);
        cancellationToken.ThrowIfCancellationRequested();

        LadderProgram current = program;
        var attempts = new List<BuildRepairAttempt>();
        var diffs = new List<BuildRepairDiff>();
        var allDiagnostics = new List<BuildRepairDiagnostic>();

        if (!await ValidateCandidateAsync(current, "initial", allDiagnostics, cancellationToken).ConfigureAwait(false))
        {
            BuildRepairStopReason reason = allDiagnostics.Any(d => d.Stage == "ir_validation" && d.Severity == DiagnosticSeverity.Error)
                ? BuildRepairStopReason.InitialValidationFailed
                : BuildRepairStopReason.StaticAnalysisFailed;
            return Result(false, current, 0, 0, reason);
        }

        for (int buildNumber = 1; ; buildNumber++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BuildRepairCompilationResult buildResult;
            try
            {
                buildResult = await _build(current, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Build delegate returned no result.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                var failure = new BuildRepairDiagnostic(
                    "build", "E_BUILD_DELEGATE_EXCEPTION", "The injected build delegate failed unexpectedly.");
                attempts.Add(new(buildNumber, false, new[] { failure }));
                allDiagnostics.Add(failure);
                return Result(false, current, buildNumber, diffs.Count, BuildRepairStopReason.NoActionableDiagnostics);
            }

            BuildRepairDiagnostic[] buildDiagnostics = (buildResult.Diagnostics ?? Array.Empty<BuildRepairDiagnostic>()).ToArray();
            attempts.Add(new(buildNumber, buildResult.Succeeded && !buildDiagnostics.Any(IsError), buildDiagnostics));
            allDiagnostics.AddRange(buildDiagnostics);

            if (buildResult.Succeeded && !buildDiagnostics.Any(IsError))
                return Result(true, current, buildNumber, diffs.Count, BuildRepairStopReason.BuildSucceeded);

            if (diffs.Count >= _options.MaxRepairRounds)
                return Result(false, current, buildNumber, diffs.Count, BuildRepairStopReason.MaximumRepairRoundsReached);

            BuildRepairDiagnostic[] actionableErrors = buildDiagnostics
                .Where(d => IsError(d) && d.IsActionable)
                .ToArray();
            if (actionableErrors.Length == 0)
                return Result(false, current, buildNumber, diffs.Count, BuildRepairStopReason.NoActionableDiagnostics);

            int repairRound = diffs.Count + 1;
            BuildRepairProposal? proposal;
            try
            {
                proposal = await _repair(current, actionableErrors, repairRound, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                var failure = new BuildRepairDiagnostic(
                    "repair", "E_REPAIR_DELEGATE_EXCEPTION", "The injected repair delegate failed unexpectedly.");
                allDiagnostics.Add(failure);
                return Result(false, current, buildNumber, diffs.Count, BuildRepairStopReason.NoRepairProposal);
            }

            if (proposal is null || proposal.Candidate is null)
            {
                allDiagnostics.Add(new BuildRepairDiagnostic(
                    "repair", "E_REPAIR_NO_PROPOSAL", "No repair proposal was returned for the actionable build diagnostics."));
                return Result(false, current, buildNumber, diffs.Count, BuildRepairStopReason.NoRepairProposal);
            }

            string beforeJson = EngineeringJson.Serialize(current);
            string afterJson = EngineeringJson.Serialize(proposal.Candidate);
            string diffText = CreateDiff(beforeJson, afterJson);
            bool semanticChange = proposal.IsSemanticChange || !HasSameExecutableIr(current, proposal.Candidate);
            if (diffText.Length > _options.MaxDiffChars)
            {
                allDiagnostics.Add(new BuildRepairDiagnostic(
                    "repair", "E_REPAIR_DIFF_BUDGET", $"Proposed repair diff exceeds the {_options.MaxDiffChars} character budget."));
                diffs.Add(new(repairRound, CleanSummary(proposal.Summary), semanticChange,
                    beforeJson, afterJson, string.Empty, Applied: false, ValidationPassed: false, ApprovalRequired: false));
                return Result(false, current, buildNumber, diffs.Count, BuildRepairStopReason.DiffBudgetExceeded);
            }

            bool approvalRequired = semanticChange && _options.RequireEngineerApprovalForSemanticChanges;
            var reviewDiff = new BuildRepairDiff(
                repairRound, CleanSummary(proposal.Summary), semanticChange,
                beforeJson, afterJson, diffText, Applied: false, ValidationPassed: false, approvalRequired);

            var candidateDiagnostics = new List<BuildRepairDiagnostic>();
            if (!await ValidateCandidateAsync(proposal.Candidate, $"repair[{repairRound}]", candidateDiagnostics, cancellationToken).ConfigureAwait(false))
            {
                allDiagnostics.AddRange(candidateDiagnostics);
                allDiagnostics.Add(new BuildRepairDiagnostic(
                    "repair", "E_REPAIR_CANDIDATE_REJECTED", "The proposed repair failed IR validation or static analysis; it was not applied."));
                diffs.Add(reviewDiff with { ValidationPassed = false });
                return Result(false, current, buildNumber, diffs.Count, BuildRepairStopReason.RepairedProgramValidationFailed);
            }

            allDiagnostics.AddRange(candidateDiagnostics);
            reviewDiff = reviewDiff with { ValidationPassed = true };

            if (approvalRequired)
            {
                if (_approve is null)
                {
                    diffs.Add(reviewDiff);
                    allDiagnostics.Add(new BuildRepairDiagnostic(
                        "repair", "E_REPAIR_APPROVAL_REQUIRED", "A semantic repair requires explicit engineer approval before it can be applied."));
                    return Result(false, current, buildNumber, diffs.Count, BuildRepairStopReason.EngineerApprovalRequired);
                }

                bool approved;
                try
                {
                    approved = await _approve(proposal, reviewDiff, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    approved = false;
                }

                if (!approved)
                {
                    diffs.Add(reviewDiff);
                    allDiagnostics.Add(new BuildRepairDiagnostic(
                        "repair", "E_REPAIR_APPROVAL_REJECTED", "The semantic repair was not approved; the current program remains unchanged."));
                    return Result(false, current, buildNumber, diffs.Count, BuildRepairStopReason.EngineerApprovalRejected);
                }
            }
            diffs.Add(reviewDiff with { Applied = true, ValidationPassed = true });
            current = proposal.Candidate;
        }

        BuildRepairResult Result(bool succeeded, LadderProgram finalProgram, int buildAttempts, int repairRounds, BuildRepairStopReason stopReason)
            => new(succeeded, finalProgram, buildAttempts, repairRounds, attempts.ToArray(), diffs.ToArray(), allDiagnostics.ToArray(), stopReason);
    }

    private async Task<bool> ValidateCandidateAsync(
        LadderProgram candidate,
        string stageSuffix,
        ICollection<BuildRepairDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        LadderValidationResult ir = LadderValidator.Validate(candidate, _variables);
        foreach (EngineeringDiagnostic diagnostic in ir.Diagnostics)
            diagnostics.Add(FromEngineeringDiagnostic("ir_validation", stageSuffix, diagnostic));
        if (!ir.Passed)
            return false;

        IReadOnlyList<EngineeringDiagnostic> staticDiagnostics;
        try
        {
            staticDiagnostics = await _staticAnalysis(candidate, cancellationToken).ConfigureAwait(false)
                ?? Array.Empty<EngineeringDiagnostic>();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            diagnostics.Add(new BuildRepairDiagnostic(
                "static_analysis", "E_STATIC_ANALYSIS_DELEGATE_EXCEPTION", "The injected static-analysis delegate failed unexpectedly."));
            return false;
        }

        foreach (EngineeringDiagnostic diagnostic in staticDiagnostics)
            diagnostics.Add(FromEngineeringDiagnostic("static_analysis", stageSuffix, diagnostic));

        return !staticDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
    }

    private static BuildRepairDiagnostic FromEngineeringDiagnostic(string stage, string suffix, EngineeringDiagnostic diagnostic)
        => new(stage, diagnostic.Code, diagnostic.Message, diagnostic.Severity, Path: $"{suffix}:{diagnostic.Path}");

    private static bool IsError(BuildRepairDiagnostic diagnostic) => diagnostic.Severity == DiagnosticSeverity.Error;

    private static bool HasSameExecutableIr(LadderProgram before, LadderProgram after)
    {
        static object Projection(LadderProgram program) => new
        {
            program.SchemaVersion,
            Networks = (program.Networks ?? Array.Empty<LadderNetwork>()).Select(network => network is null ? null : new
            {
                network.Id,
                Nodes = (network.Nodes ?? Array.Empty<LadderNode>()).Select(node => node is null ? null : new
                {
                    node.Id,
                    node.Kind,
                    node.Variable,
                    node.Parameters,
                    node.Ports
                }).ToArray(),
                Connections = network.Connections ?? Array.Empty<LadderConnection>()
            }).ToArray()
        };

        return string.Equals(
            EngineeringJson.Serialize(Projection(before)),
            EngineeringJson.Serialize(Projection(after)),
            StringComparison.Ordinal);
    }

    private static string CreateDiff(string beforeJson, string afterJson)
        => $"--- before/program.json\n+++ after/program.json\n-{beforeJson}\n+{afterJson}";

    private static string CleanSummary(string? value)
    {
        string summary = (value ?? string.Empty).Trim();
        if (summary.Length > 2048)
            summary = summary[..2048];
        return summary;
    }
}
