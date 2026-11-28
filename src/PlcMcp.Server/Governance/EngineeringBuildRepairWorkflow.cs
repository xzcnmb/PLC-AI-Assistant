using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Analyzers;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Vendors.Abstractions;
using PlcMcp.Engineering.Workers.External;

namespace PlcMcp.Server.Governance;

/// <summary>Host-owned configuration. Request JSON cannot select a backend, executable or filesystem path.</summary>
public sealed record EngineeringBuildRepairWorkflowOptions(
    EngineeringTarget Target,
    int MaxRepairRounds = 3,
    int MaxDiffChars = 65_536);

public sealed record EngineeringBuildRepairWorkflowRequest(
    EngineeringProject Project,
    LadderProgram Program,
    EngineeringTarget Target,
    string WorkCopyId,
    IReadOnlyCollection<string>? TestedRequirementIds = null);

/// <summary>Produced by an external approval host; the workflow never signs its own approval.</summary>
public sealed record EngineeringRepairApprovalSubmission(
    EngineeringRepairApprovalBinding Binding,
    ApprovalBinding HumanApproval);

/// <summary>
/// Adapts an explicitly injected offline backend to the existing workflow executor. Every build gets
/// a new backend-owned copy, and successful builds must pass save, reopen and export gates. This
/// adapter starts no scheduler, IDE, shell or PLC connection and is not registered with MCP by default.
/// </summary>
public sealed class EngineeringBuildRepairWorkflow
{
    public const string WorkflowKind = "build_repair";
    public const int MaxRequestBytes = 131_072;
    public const int MaxResponseBytes = 1_500_000;
    public const int MaxDiagnostics = 100;
    public const int MaxArtifacts = 32;
    private static readonly JsonSerializerOptions JsonOptions = new(EngineeringJson.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32
    };

    private readonly ILadderEngineeringBackend _backend;
    private readonly EngineeringBuildRepairWorkflowOptions _options;
    private readonly Func<LadderProgram, IReadOnlyList<BuildRepairDiagnostic>, int, CancellationToken, Task<BuildRepairProposal?>>? _repair;
    private readonly Func<BuildRepairProposal, BuildRepairDiff, CancellationToken, Task<bool>>? _approve;
    private readonly EngineeringProjectArtifactStore? _projects;
    private readonly EngineeringRepairApprovalBindingVerifier? _approvalVerifier;
    private readonly Func<EngineeringRepairApprovalFacts, BuildRepairDiff, CancellationToken, Task<EngineeringRepairApprovalSubmission?>>? _requestApproval;

    public EngineeringBuildRepairWorkflow(
        ILadderEngineeringBackend backend,
        EngineeringBuildRepairWorkflowOptions options,
        Func<LadderProgram, IReadOnlyList<BuildRepairDiagnostic>, int, CancellationToken, Task<BuildRepairProposal?>>? repair = null,
        Func<BuildRepairProposal, BuildRepairDiff, CancellationToken, Task<bool>>? approve = null,
        EngineeringProjectArtifactStore? projectStore = null,
        EngineeringRepairApprovalBindingVerifier? approvalVerifier = null,
        Func<EngineeringRepairApprovalFacts, BuildRepairDiff, CancellationToken, Task<EngineeringRepairApprovalSubmission?>>? requestApproval = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ValidateTarget(options.Target);
        if (options.Target.Vendor != backend.Vendor)
            throw new ArgumentException("The configured target vendor must match the injected backend.", nameof(options));
        if (options.MaxRepairRounds is < 0 or > 3 || options.MaxDiffChars is <= 0 or > 65_536)
            throw new ArgumentOutOfRangeException(nameof(options), "Workflow repair limits exceed the hard ceilings.");
        _repair = repair;
        _approve = approve;
        if ((approvalVerifier is null) != (requestApproval is null))
            throw new ArgumentException("A bound approval provider and verifier must be configured together.");
        if (approvalVerifier is not null && projectStore is null)
            throw new ArgumentException("Bound repair approvals require an immutable persisted source project.");
        _projects = projectStore;
        _approvalVerifier = approvalVerifier;
        _requestApproval = requestApproval;
    }

    public EngineeringWorkflowJobOperation Operation => ExecuteAsync;

    public async Task<string> ExecuteAsync(EngineeringWorkflowJobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        using IDisposable? commitScope = _projects?.BeginCommitScope(context.ArtifactCommitGate);
        var diagnostics = new List<BuildRepairDiagnostic>();
        var lifecycle = new List<LifecycleEvidence>();
        var diffArtifacts = new List<StoredEngineeringArtifact>();
        var approvalDecisions = new List<EngineeringRepairApprovalDecision>();
        bool isSimulation = false;
        bool vendorCompileExecuted = false;
        bool vendorBuildSucceeded = false;
        BackendCapabilityReport? capabilities = null;
        BuildRepairResult? repairResult = null;
        BackendArtifactResult? exported = null;
        EngineeringBuildRepairWorkflowRequest request;
        string? activeWorkspace = null;

        try
        {
            request = ParseRequest(context);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidDataException)
        {
            return Failure(context, "invalid", "E_BUILD_WORKFLOW_REQUEST", "Request must contain a bounded project, Ladder IR, exact configured target and work-copy identifier.");
        }

        try
        {
            string sourceProjectSha256 = Hash(EngineeringJson.Serialize(request.Project));
            if (_projects is not null)
            {
                StoredEngineeringProjectSnapshot snapshot = _projects.ReadMatchingRepairProjectSnapshot(request.Project);
                sourceProjectSha256 = snapshot.Artifact.Sha256;
            }
            context.ReportProgress(5, "Checking the exact offline backend capability.");
            capabilities = await _backend.GetCapabilitiesAsync(request.Target, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            isSimulation = capabilities.IsSimulation;
            if (!capabilities.ExactTargetMatched || capabilities.Target != request.Target
                || capabilities.Status == CapabilityStatus.Unsupported
                || (!isSimulation && (!capabilities.LocalInstallationChecked || !capabilities.NativeLadderVerified))
                || !CanRunOperation(capabilities, "generate") || !CanRunOperation(capabilities, "build"))
            {
                return Failure(context, "unsupported", "E_BUILD_BACKEND_UNAVAILABLE", "The exact target and required backend operations have no usable offline evidence.", isSimulation);
            }

            var agent = new BuildRepairAgent(
                build: async (program, token) =>
                {
                    int attempt = lifecycle.Count(stage => stage.Stage == "generate") + 1;
                    string workspace = $"br-{request.WorkCopyId}-{context.JobId}-b{attempt}";
                    context.ReportProgress(Math.Min(15 + attempt * 10, 60), $"Generating independent build copy {attempt}.");
                    BackendArtifactResult generated = await _backend.GenerateProjectAsync(
                        new LadderBackendProjectRequest(request.Target, request.Project, program, workspace), token).ConfigureAwait(false);
                    if (!Record("generate", workspace, generated))
                        return new BuildRepairCompilationResult(false, BoundDiagnostics(generated.Diagnostics, "generate", forceNonActionable: true));

                    activeWorkspace = workspace;
                    BackendBuildResult built = await _backend.BuildAsync(workspace, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    isSimulation |= built.IsSimulation;
                    bool executed = !isSimulation && built.VendorCompileExecuted;
                    vendorCompileExecuted |= executed;
                    vendorBuildSucceeded = executed && built.Compilation.Succeeded;
                    BuildRepairDiagnostic[] buildDiagnostics = BoundDiagnostics(built.Compilation.Diagnostics, "build");
                    bool succeeded = built.Compilation.Succeeded && built.Status != CapabilityStatus.Unsupported
                        && !built.Compilation.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
                    lifecycle.Add(new("build", workspace, succeeded, built.IsSimulation, false, false,
                        BoundArtifactDescriptors(built.Artifacts)));
                    if (!succeeded && buildDiagnostics.Length == 0)
                        buildDiagnostics = [Error("E_BUILD_BACKEND_FAILED", "Backend build did not succeed.", "build")];
                    return new BuildRepairCompilationResult(succeeded, buildDiagnostics);
                },
                repair: async (program, errors, round, token) =>
                {
                    if (_repair is null) return null;
                    BuildRepairProposal? proposed = await _repair(program, errors, round, token).ConfigureAwait(false);
                    if (proposed?.Candidate is null) return null;
                    if (!IsBoundedCandidate(proposed.Candidate))
                    {
                        diagnostics.Add(Error("E_BUILD_REPAIR_CANDIDATE_BUDGET", "Repair candidate exceeds the bounded Ladder IR contract.", "repair"));
                        return null;
                    }
                    return proposed;
                },
                staticAnalysis: (program, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    EngineeringStaticAnalysisResult analysis = EngineeringStaticAnalyzer.Analyze(
                        new EngineeringStaticAnalysisRequest(request.Project, program, request.TestedRequirementIds));
                    return Task.FromResult(analysis.Diagnostics);
                },
                variables: request.Project.Variables,
                // The legacy host callback is only a simulator hook. A native semantic repair
                // always requires the external, consumed approval binding below.
                approve: _requestApproval is not null ? ApproveBoundAsync : isSimulation ? _approve : null,
                options: new BuildRepairAgentOptions(_options.MaxRepairRounds, RequireEngineerApprovalForSemanticChanges: true, _options.MaxDiffChars));

            repairResult = await agent.RunAsync(request.Program, cancellationToken).ConfigureAwait(false);
            diagnostics.AddRange(BoundDiagnostics(repairResult.Diagnostics, "build_repair"));
            if (_projects is not null)
                foreach (BuildRepairDiff diff in repairResult.Diffs)
                    AddDiffArtifact(_projects.SaveRepairDiffEvidence(request.Project, request.Target, diff));
            if (repairResult.Succeeded && activeWorkspace is not null)
            {
                if (!CanRunOperation(capabilities, "save") || !CanRunOperation(capabilities, "reopen") || !CanRunOperation(capabilities, "export"))
                    diagnostics.Add(Error("E_BUILD_LIFECYCLE_UNSUPPORTED", "Save, reopen and export must all be supported before the offline lifecycle can complete.", "lifecycle"));
                else
                {
                    context.ReportProgress(75, "Saving and reopening the successful working copy.");
                    BackendArtifactResult saved = await _backend.SaveProjectAsync(activeWorkspace, cancellationToken).ConfigureAwait(false);
                    if (Record("save", activeWorkspace, saved))
                    {
                        BackendArtifactResult reopened = await _backend.ReopenProjectAsync(activeWorkspace, cancellationToken).ConfigureAwait(false);
                        if (Record("reopen", activeWorkspace, reopened))
                        {
                            context.ReportProgress(90, "Exporting backend evidence after save and reopen.");
                            exported = await _backend.ExportProjectAsync(activeWorkspace, cancellationToken).ConfigureAwait(false);
                            Record("export", activeWorkspace, exported);
                        }
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            bool success = repairResult.Succeeded && exported is { Success: true } && exported.Status != CapabilityStatus.Unsupported
                && !diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error && diagnostic.Stage == "lifecycle");
            // Every stage contributes evidence. A simulated stage invalidates a native-compile claim
            // even if an earlier stage reported that a vendor compiler had executed.
            bool effectiveVendorCompileExecuted = !isSimulation && vendorCompileExecuted;
            string response = SerializeResponse(new
            {
                status = success ? "completed" : repairResult.StopReason == BuildRepairStopReason.EngineerApprovalRequired ? "approval_required" : "not_built",
                capabilityStatus = isSimulation ? "Simulated" : "Experimental",
                context.JobId,
                context.ProjectId,
                target = request.Target,
                backend = Cap(_backend.Name, 128),
                isSimulation,
                nativeVendorArtifactGenerated = success && !isSimulation && capabilities.NativeLadderVerified && exported!.IsVendorNativePackage,
                vendorCompile = new { status = effectiveVendorCompileExecuted ? vendorBuildSucceeded ? "succeeded" : "failed" : "not_run", executed = effectiveVendorCompileExecuted },
                lifecycleCompleted = success,
                lifecycle,
                sourceProgramSha256 = Hash(EngineeringJson.Serialize(request.Program)),
                initialSourceProgramSha256 = Hash(EngineeringJson.Serialize(request.Program)),
                sourceProjectSha256,
                resultProgramSha256 = Hash(EngineeringJson.Serialize(repairResult.Program)),
                finalProgramJson = EngineeringJson.Serialize(repairResult.Program),
                repair = new { repairResult.Succeeded, repairResult.StopReason, repairResult.BuildAttempts, repairResult.RepairRounds, repairResult.Diffs },
                diagnostics = BoundDiagnostics(diagnostics, "workflow"),
                evidence = capabilities.Evidence.Take(32).Select(value => Cap(value, 1024)).ToArray(),
                artifacts = exported is null ? Array.Empty<WorkerArtifactDescriptor>() : BoundArtifactDescriptors(exported.Artifacts.Select(artifact => artifact.Descriptor).ToArray()),
                artifactsPersisted = exported?.Persisted ?? false,
                diffArtifactsPersisted = repairResult.Diffs.Count > 0 && _projects is not null,
                diffArtifacts,
                approvalVerification = new
                {
                    mode = _requestApproval is not null ? "external_hash_bound" : isSimulation ? "simulation_host_hook" : "external_binding_required",
                    sourceProgramHashScope = "Each decision binds the source program in that repair round's diff.BeforeJson; sourceProgramSha256/initialSourceProgramSha256 describe the original request program.",
                    decisions = approvalDecisions,
                    authorizesPhysicalAction = false
                },
                requiresEngineerReview = true
            });
            return response;

            void AddDiffArtifact(StoredEngineeringArtifact artifact)
            {
                if (diffArtifacts.All(existing => existing.ArtifactId != artifact.ArtifactId)) diffArtifacts.Add(artifact);
            }

            async Task<bool> ApproveBoundAsync(BuildRepairProposal proposal, BuildRepairDiff diff, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                // Publish the reviewable proposal before asking the external reviewer. This is
                // evidence only; no signature, approval or native compile is inferred from it.
                AddDiffArtifact(_projects!.SaveRepairDiffEvidence(request.Project, request.Target, diff));
                EngineeringRepairApprovalFacts facts = Observe();
                EngineeringRepairApprovalSubmission? submission = await _requestApproval!(facts, diff, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (submission is null) return false;
                // Re-read after the asynchronous review so a changed source/candidate cannot use
                // an approval that was bound to the earlier proposal.
                EngineeringRepairApprovalDecision decision = await _approvalVerifier!.VerifyAndConsumeAsync(
                    submission.Binding, Observe(), submission.HumanApproval, cancellationToken: token).ConfigureAwait(false);
                approvalDecisions.Add(decision);
                if (!decision.IsAuthorized)
                    diagnostics.Add(Error(decision.ReasonCode, "The external approval does not authorize this exact repair.", "approval"));
                return decision.IsAuthorized;

                EngineeringRepairApprovalFacts Observe()
                {
                    StoredEngineeringProjectSnapshot storedSource = _projects!.ReadMatchingRepairProjectSnapshot(request.Project);
                    if (!string.Equals(storedSource.Artifact.Sha256, sourceProjectSha256, StringComparison.Ordinal))
                        throw new EngineeringProjectStoreException("E_PROJECT_CONFLICT", "The persisted repair source changed during review.");
                    return EngineeringRepairApprovalFacts.Create(request.Project.ProjectId,
                        EngineeringRepairTargetFingerprint.From(request.Target), storedSource.Artifact.Sha256,
                        EngineeringRepairHashing.ComputeContentSha256(diff.BeforeJson),
                        EngineeringRepairHashing.ComputeProgramSha256(proposal.Candidate),
                        EngineeringRepairHashing.ComputeDiffSha256(diff), diff.RepairRound, _options.MaxRepairRounds);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (EngineeringProjectStoreException error)
        {
            return Failure(context, "not_built", error.Code, error.Message, isSimulation);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return Failure(context, "not_built", "E_BUILD_WORKFLOW_FAILED", "The offline backend workflow failed; no additional lifecycle success is inferred.", isSimulation);
        }

        bool Record(string stage, string workspace, BackendArtifactResult result)
        {
            cancellationToken.ThrowIfCancellationRequested();
            isSimulation |= result.IsSimulation;
            diagnostics.AddRange(BoundDiagnostics(result.Diagnostics, "lifecycle"));
            bool succeeded = result.Success && result.Status != CapabilityStatus.Unsupported
                && !result.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            lifecycle.Add(new(stage, workspace, succeeded, result.IsSimulation, result.IsVendorNativePackage, result.Persisted,
                BoundArtifactDescriptors(result.Artifacts.Select(artifact => artifact.Descriptor).ToArray())));
            if (!succeeded)
                diagnostics.Add(Error("E_BUILD_LIFECYCLE_GATE", $"Backend {stage} gate failed.", "lifecycle"));
            return succeeded;
        }
    }

    private EngineeringBuildRepairWorkflowRequest ParseRequest(EngineeringWorkflowJobExecutionContext context)
    {
        if (context.WorkflowKind != WorkflowKind || !Token(context.JobId, 96)
            || string.IsNullOrWhiteSpace(context.RequestJson) || Encoding.UTF8.GetByteCount(context.RequestJson) > MaxRequestBytes)
            throw new InvalidDataException("Invalid workflow context.");
        using JsonDocument document = JsonDocument.Parse(context.RequestJson, new JsonDocumentOptions { MaxDepth = 32 });
        RejectDuplicates(document.RootElement);
        EngineeringBuildRepairWorkflowRequest request = JsonSerializer.Deserialize<EngineeringBuildRepairWorkflowRequest>(context.RequestJson, JsonOptions)
            ?? throw new InvalidDataException("Request is absent.");
        if (request.Project is null || request.Program is null || request.Target is null || !Token(request.WorkCopyId, 64)
            || request.Target != _options.Target || request.Project.ProjectId != context.ProjectId
            || request.Project.Vendor != request.Target.Vendor || request.Project.ProductLine != request.Target.ProductLine
            || request.Project.CpuModel != request.Target.CpuModel || request.Project.EngineeringSoftware is not { } software
            || software.Name != request.Target.IdeName || software.Version != request.Target.IdeVersion)
            throw new InvalidDataException("Request does not match the exact target or job identity.");
        ValidateTarget(request.Target);
        if (!EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Project, document.RootElement.GetProperty("project")).Passed
            || !EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Ladder, document.RootElement.GetProperty("program")).Passed
            || !IsBoundedCandidate(request.Program)
            || request.TestedRequirementIds is { } traces && (traces.Count > 500 || traces.Any(trace => string.IsNullOrWhiteSpace(trace) || trace.Length > 128)))
            throw new InvalidDataException("Request does not satisfy the bounded engineering schemas.");
        return request;
    }

    private static bool IsBoundedCandidate(LadderProgram candidate)
    {
        if (candidate.Networks is null || candidate.Networks.Count > 100) return false;
        long nodes = 0;
        long wires = 0;
        foreach (LadderNetwork network in candidate.Networks)
        {
            if (network?.Nodes is null || network.Connections is null) return false;
            nodes += network.Nodes.Count;
            wires += network.Connections.Count;
            if (nodes > 5000 || wires > 20_000) return false;
        }
        using var stream = new BoundedStream(MaxRequestBytes);
        try
        {
            JsonSerializer.Serialize(stream, candidate, JsonOptions);
            return EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Ladder, Encoding.UTF8.GetString(stream.ToArray())).Passed;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or NotSupportedException)
        {
            return false;
        }
    }

    private static void ValidateTarget(EngineeringTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!Enum.IsDefined(target.Vendor) || new[] { target.ProductLine, target.CpuModel, target.IdeName, target.IdeVersion }
            .Any(value => string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl))
            || target.RuntimeVersion is { } runtime && (runtime.Length > 128 || runtime.Any(char.IsControl)))
            throw new ArgumentException("A bounded exact CPU/IDE target is required.", nameof(target));
    }

    private static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate JSON member.");
                RejectDuplicates(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (JsonElement item in element.EnumerateArray()) RejectDuplicates(item);
    }

    private static bool Token(string? value, int maximum)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool CanRunOperation(BackendCapabilityReport report, string operation)
        => report.Operations.Any(item => item.Name == operation && item.Status != CapabilityStatus.Unsupported);

    private static BuildRepairDiagnostic[] BoundDiagnostics(IEnumerable<BuildRepairDiagnostic>? source, string stage, bool forceNonActionable = false)
        => (source ?? Array.Empty<BuildRepairDiagnostic>()).Take(MaxDiagnostics).Select(item => item with
        {
            Stage = stage,
            Code = Cap(item.Code, 128),
            Message = Cap(item.Message, 2048),
            Path = item.Path is null ? null : Cap(item.Path, 512),
            File = item.File is null ? null : Cap(item.File, 512),
            Vendor = item.Vendor is null ? null : Cap(item.Vendor, 128),
            IdeVersion = item.IdeVersion is null ? null : Cap(item.IdeVersion, 128),
            SourceSnippet = item.SourceSnippet is null ? null : Cap(item.SourceSnippet, 2048),
            SuggestedFix = item.SuggestedFix is null ? null : Cap(item.SuggestedFix, 2048),
            RawDiagnostic = item.RawDiagnostic is null ? null : Cap(item.RawDiagnostic, 4096),
            IsActionable = item.IsActionable && !forceNonActionable
        }).ToArray();

    private static WorkerArtifactDescriptor[] BoundArtifactDescriptors(IEnumerable<WorkerArtifactDescriptor>? source)
        => (source ?? Array.Empty<WorkerArtifactDescriptor>()).Take(MaxArtifacts).Select(item => item with
        {
            Name = Cap(item.Name, 128), RelativePath = Cap(item.RelativePath, 256), ArtifactType = Cap(item.ArtifactType, 128), Sha256 = Cap(item.Sha256, 64)
        }).ToArray();

    private static BuildRepairDiagnostic Error(string code, string message, string stage) => new(stage, code, message);
    private static string Cap(string? text, int maximum) => text is null ? string.Empty : text.Length <= maximum ? text : text[..maximum];
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Failure(EngineeringWorkflowJobExecutionContext context, string status, string code, string message, bool simulation = false)
        => JsonSerializer.Serialize(new
        {
            status, capabilityStatus = simulation ? "Simulated" : "Unsupported", context.JobId, context.ProjectId,
            isSimulation = simulation, nativeVendorArtifactGenerated = false, vendorCompile = new { status = "not_run", executed = false },
            lifecycleCompleted = false, diagnostics = new[] { Error(code, message, "workflow") }, artifactsPersisted = false, diffArtifactsPersisted = false
        }, JsonOptions);

    private static string SerializeResponse(object value)
    {
        using var stream = new BoundedStream(MaxResponseBytes);
        JsonSerializer.Serialize(stream, value, JsonOptions);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private sealed record LifecycleEvidence(string Stage, string Workspace, bool Success, bool IsSimulation, bool IsVendorNativePackage, bool Persisted, IReadOnlyList<WorkerArtifactDescriptor> Artifacts);

    private sealed class BoundedStream(int maximumBytes) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Length + count > maximumBytes) throw new InvalidDataException("Workflow JSON exceeds its byte budget.");
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Length + buffer.Length > maximumBytes) throw new InvalidDataException("Workflow JSON exceeds its byte budget.");
            base.Write(buffer);
        }
    }
}
