using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Planning;
using PlcMcp.Engineering.Requirements;

namespace PlcMcp.Engineering.Application;

/// <summary>
/// Selects which deterministic compilation path <see cref="EngineeringOrchestrator.Compile"/> executed.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EngineeringCompilationMode
{
    Request,
    Lowering
}

/// <summary>
/// Unified offline application result for deterministic LD/ST generation.
/// Preserves lowering partial-compilation scope, engineer/safety review gates, and explicit
/// non-native/non-verified boundaries. On any error, no partial Project, Program, or ST is returned.
/// </summary>
public sealed record EngineeringCompileResult(
    EngineeringCompilationMode? Mode,
    EngineeringProject? Project,
    LadderProgram? Program,
    string? StructuredText,
    IReadOnlyList<EngineeringDiagnostic> Diagnostics)
{
    private static readonly IReadOnlyDictionary<string, string> EmptyStateVariables =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>());

    public DeterministicGenerationRequest? GenerationRequest { get; init; }
    public IReadOnlyDictionary<string, string> StateVariables { get; init; } = EmptyStateVariables;
    public string? CompiledMachineId { get; init; }
    public IReadOnlyList<string> UncompiledObjectIds { get; init; } = Array.Empty<string>();
    public int UncompiledObjectCount { get; init; }
    public bool UncompiledObjectListTruncated { get; init; }
    public bool RequiresEngineerReview => true;
    public bool RequiresSafetyReview { get; init; }
    public bool NativeVendorArtifactGenerated => false;
    public CapabilityStatus CapabilityStatus => CapabilityStatus.Experimental;
    public bool VendorCompileExecuted => false;

    public bool Success => Project is not null
        && Program is not null
        && StructuredText is not null
        && Diagnostics.All(diagnostic => diagnostic.Severity != DiagnosticSeverity.Error);
}

/// <summary>
/// Reusable offline engineering application orchestrator free of HTTP, artifact-store, and raw JSON transport concerns.
/// Delegates directly to the bounded engineering engines without relaxing limits or invoking vendor IDEs.
/// </summary>
public class EngineeringOrchestrator
{
    private readonly ControlProjectPlanner _planner;

    public EngineeringOrchestrator()
        : this(new ControlProjectPlanner())
    {
    }

    public EngineeringOrchestrator(ControlProjectPlanner planner)
    {
        _planner = planner ?? throw new ArgumentNullException(nameof(planner));
    }

    public async Task<RequirementAnalysisResult> AnalyzeAsync(
        RequirementAnalysisRequest request,
        IRequirementAnalysisProvider provider,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(provider);
        cancellationToken.ThrowIfCancellationRequested();

        var analyzer = new RequirementAnalyzer(provider);
        RequirementAnalysisResult result = await analyzer.AnalyzeAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public ControlProjectPlanResult Plan(ControlProjectPlanRequest request)
        => Plan(request, CancellationToken.None);

    public ControlProjectPlanResult Plan(
        ControlProjectPlanRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        ControlProjectPlanResult result = _planner.Plan(request);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public StateMachineLoweringResult Lower(
        EngineeringProject project,
        StateMachineLoweringRequest request)
        => Lower(project, request, CancellationToken.None);

    public StateMachineLoweringResult Lower(
        EngineeringProject project,
        StateMachineLoweringRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StateMachineLoweringResult result = StateMachineLowerer.Lower(project, request);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public LadderGenerationResult GenerateLadder(
        EngineeringProject project,
        DeterministicGenerationRequest request)
        => GenerateLadder(project, request, CancellationToken.None);

    public LadderGenerationResult GenerateLadder(
        EngineeringProject project,
        DeterministicGenerationRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LadderGenerationResult result = DeterministicLogicGenerator.GenerateLadder(project, request);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public StructuredTextGenerationResult GenerateStructuredText(
        EngineeringProject project,
        DeterministicGenerationRequest request)
        => GenerateStructuredText(project, request, CancellationToken.None);

    public StructuredTextGenerationResult GenerateStructuredText(
        EngineeringProject project,
        DeterministicGenerationRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StructuredTextGenerationResult result = DeterministicLogicGenerator.GenerateStructuredText(project, request);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>
    /// Coordinates deterministic LD + ST compilation using exactly one of <paramref name="request"/> or <paramref name="lowering"/>.
    /// In lowering mode, <see cref="StateMachineLowerer.Lower"/> is invoked once and its uncompiled scope manifest is preserved.
    /// In request mode, both LD and ST are generated from the same input; if either fails, no partial artifact is returned.
    /// </summary>
    public EngineeringCompileResult Compile(
        EngineeringProject project,
        DeterministicGenerationRequest? request = null,
        StateMachineLoweringRequest? lowering = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var inputDiagnostics = new List<EngineeringDiagnostic>();
        if (project is null)
        {
            inputDiagnostics.Add(new(
                "GEN_PROJECT_REQUIRED",
                "Engineering project is required.",
                "project"));
        }

        if ((request is null) == (lowering is null))
        {
            inputDiagnostics.Add(new(
                "E_GENERATION_MODE",
                "Provide exactly one non-null request or lowering specification.",
                "payload"));
        }

        if (inputDiagnostics.Count > 0)
        {
            EngineeringCompilationMode? mode = (request is null) == (lowering is null)
                ? null
                : lowering is not null
                    ? EngineeringCompilationMode.Lowering
                    : EngineeringCompilationMode.Request;

            return new EngineeringCompileResult(
                Mode: mode,
                Project: null,
                Program: null,
                StructuredText: null,
                Diagnostics: inputDiagnostics)
            {
                RequiresSafetyReview = HasSafetyReviewTrigger(project)
            };
        }

        if (lowering is not null)
        {
            StateMachineLoweringResult lowered = Lower(project!, lowering, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (!lowered.Success)
            {
                return new EngineeringCompileResult(
                    Mode: EngineeringCompilationMode.Lowering,
                    Project: null,
                    Program: null,
                    StructuredText: null,
                    Diagnostics: lowered.Diagnostics)
                {
                    RequiresSafetyReview = HasSafetyReviewTrigger(project)
                };
            }

            return new EngineeringCompileResult(
                Mode: EngineeringCompilationMode.Lowering,
                Project: lowered.Project,
                Program: lowered.Program,
                StructuredText: lowered.StructuredText,
                Diagnostics: lowered.Diagnostics)
            {
                GenerationRequest = lowered.GenerationRequest,
                StateVariables = lowered.StateVariables,
                CompiledMachineId = lowered.CompiledMachineId,
                UncompiledObjectIds = lowered.UncompiledObjectIds,
                UncompiledObjectCount = lowered.UncompiledObjectCount,
                UncompiledObjectListTruncated = lowered.UncompiledObjectListTruncated,
                RequiresSafetyReview = HasSafetyReviewTrigger(lowered.Project ?? project)
            };
        }

        LadderGenerationResult ladder = GenerateLadder(project!, request!, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        StructuredTextGenerationResult structuredText = GenerateStructuredText(project!, request!, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        EngineeringDiagnostic[] combinedDiagnostics = ladder.Diagnostics
            .Concat(structuredText.Diagnostics)
            .Distinct()
            .ToArray();

        bool succeeded = ladder.Success
            && structuredText.Success
            && combinedDiagnostics.All(diagnostic => diagnostic.Severity != DiagnosticSeverity.Error);

        if (!succeeded)
        {
            return new EngineeringCompileResult(
                Mode: EngineeringCompilationMode.Request,
                Project: null,
                Program: null,
                StructuredText: null,
                Diagnostics: combinedDiagnostics)
            {
                RequiresSafetyReview = HasSafetyReviewTrigger(project)
            };
        }

        return new EngineeringCompileResult(
            Mode: EngineeringCompilationMode.Request,
            Project: project,
            Program: ladder.Program,
            StructuredText: structuredText.Source,
            Diagnostics: combinedDiagnostics)
        {
            GenerationRequest = request,
            RequiresSafetyReview = HasSafetyReviewTrigger(project)
        };
    }

    private static bool HasSafetyReviewTrigger(EngineeringProject? project)
    {
        if (project is null)
            return false;

        bool hasSafetyRequirement = project.Requirements is not null
            && project.Requirements.Any(requirement =>
                requirement is not null && requirement.Category == RequirementCategory.SafetyRelated);

        if (hasSafetyRequirement)
            return true;

        return project.Variables is not null
            && project.Variables.Any(variable =>
                variable is not null && IsSafetyClassification(variable.SafetyClassification));
    }

    private static bool IsSafetyClassification(string? classification) =>
        !string.IsNullOrWhiteSpace(classification)
        && (classification.Contains("安全", StringComparison.OrdinalIgnoreCase)
            || classification.Contains("safety", StringComparison.OrdinalIgnoreCase)
            || classification.Contains("sil", StringComparison.OrdinalIgnoreCase));
}
