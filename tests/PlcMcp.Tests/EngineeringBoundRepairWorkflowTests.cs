using System.Text.Json;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Vendors.Abstractions;
using PlcMcp.Engineering.Workers.External;
using PlcMcp.Runtime.Governance;
using PlcMcp.Server.Governance;

namespace PlcMcp.Tests;

/// <summary>
/// Exercises the real durable workflow and binding policy with an explicitly fake external
/// identity/consumption service and in-memory backend. No test invokes an IDE or proves native LD.
/// </summary>
public sealed class EngineeringBoundRepairWorkflowTests
{
    private static readonly EngineeringTarget Target = new(PlcVendor.Generic, "test-line", "test-cpu", "Test-only mock IDE", "1.0", "1.0");

    [Fact]
    public async Task BoundApprovalConsumesOnceBeforeRebuildAndPersistsBothReviewableDiffStates()
    {
        await using var host = new Host();
        var backend = new FailOriginalMockBackend();
        var external = new TestOnlyConsumingApprovalVerifier();
        var verifier = new EngineeringRepairApprovalBindingVerifier(external);
        int approvalCalls = 0;
        var workflow = new EngineeringBuildRepairWorkflow(backend, new(Target), repair: Repair,
            projectStore: host.Projects, approvalVerifier: verifier, requestApproval: (facts, diff, token) =>
            {
                token.ThrowIfCancellationRequested();
                approvalCalls++;
                Assert.Equal(host.Source.Artifact.Sha256, facts.SourceProjectSha256);
                Assert.Equal(EngineeringRepairHashing.ComputeProgramSha256(host.Request.Program), facts.SourceProgramSha256);
                Assert.Equal(EngineeringRepairHashing.ComputeContentSha256(diff.AfterJson), facts.CandidateProgramSha256);
                Assert.Equal(EngineeringRepairHashing.ComputeDiffSha256(diff), facts.DiffSha256);
                Assert.Equal(EngineeringRepairTargetFingerprint.From(Target).TargetSha256, facts.Target.TargetSha256);
                Assert.Equal(1, facts.RepairRound);
                Assert.Equal(3, facts.MaxRepairRounds);
                StoredEngineeringArtifact evidence = Assert.Single(host.Projects.GetArtifacts(host.Request.Project.ProjectId), artifact => artifact.Kind == "repair-diff-json");
                using JsonDocument persisted = JsonDocument.Parse(host.Projects.ReadArtifact(host.Request.Project.ProjectId, evidence.ArtifactId, "repair-diff-json").Content);
                Assert.Equal(facts.SourceProjectSha256, persisted.RootElement.GetProperty("sourceProjectSha256").GetString());
                Assert.Equal(facts.DiffSha256, persisted.RootElement.GetProperty("diffSha256").GetString());
                Assert.False(persisted.RootElement.GetProperty("diff").GetProperty("applied").GetBoolean());
                Assert.Equal("not_verified", persisted.RootElement.GetProperty("approvalStatus").GetString());
                return Task.FromResult<EngineeringRepairApprovalSubmission?>(Submission(facts));
            });

        JsonElement response = await host.Run(workflow);
        Assert.Equal("completed", response.GetProperty("status").GetString());
        Assert.True(response.GetProperty("lifecycleCompleted").GetBoolean());
        Assert.Equal(EngineeringRepairHashing.ComputeProgramSha256(host.Request.Program), response.GetProperty("initialSourceProgramSha256").GetString());
        Assert.Equal(response.GetProperty("sourceProgramSha256").GetString(), response.GetProperty("initialSourceProgramSha256").GetString());
        Assert.Equal(1, approvalCalls);
        Assert.Equal(1, external.ConsumeCalls);
        Assert.Equal(2, backend.BuildCalls);
        Assert.Equal(2, backend.Workspaces.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(new[] { "generate", "build", "generate", "build", "save", "reopen", "export" },
            response.GetProperty("lifecycle").EnumerateArray().Select(value => value.GetProperty("stage").GetString()));
        Assert.Equal(1, backend.SaveCalls);
        Assert.Equal(1, backend.ReopenCalls);
        Assert.Equal(1, backend.ExportCalls);
        Assert.True(response.GetProperty("diffArtifactsPersisted").GetBoolean());
        Assert.Equal(2, response.GetProperty("diffArtifacts").GetArrayLength());
        Assert.Equal(2, host.Projects.GetArtifacts(host.Request.Project.ProjectId).Count(artifact => artifact.Kind == "repair-diff-json"));
        JsonElement decision = Assert.Single(response.GetProperty("approvalVerification").GetProperty("decisions").EnumerateArray());
        Assert.True(decision.GetProperty("isAuthorized").GetBoolean());
        Assert.True(decision.GetProperty("consumed").GetBoolean());
        Assert.False(decision.GetProperty("physicalActionPermitted").GetBoolean());
        Assert.False(decision.GetProperty("isNativeVerifiedEvidence").GetBoolean());
        Assert.False(decision.GetProperty("vendorCompileEvidence").GetBoolean());
        AssertSimulatedEvidence(response);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CandidateMismatchOrMutationDuringApprovalCannotAuthorizeAnotherProgram(bool mutateCandidate)
    {
        await using var host = new Host();
        var backend = new FailOriginalMockBackend();
        var external = new TestOnlyConsumingApprovalVerifier();
        LadderProgram candidate = Program(LadderElementKind.NormallyClosedContact);
        var workflow = new EngineeringBuildRepairWorkflow(backend, new(Target),
            repair: (_, _, _, _) => Task.FromResult<BuildRepairProposal?>(new(candidate, "Invert contact", false)),
            projectStore: host.Projects, approvalVerifier: new(external), requestApproval: async (facts, _, token) =>
            {
                EngineeringRepairApprovalSubmission submission = Submission(facts,
                    wrongCandidateHash: mutateCandidate ? null : new string('0', 64));
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                if (mutateCandidate)
                    ((List<LadderNode>)candidate.Networks[0].Nodes)[1] = new LadderNode
                    {
                        Id = "contact", Kind = LadderElementKind.NormallyOpenContact, Variable = "Start"
                    };
                return submission;
            });

        JsonElement response = await host.Run(workflow);
        AssertDenied(response, EngineeringRepairApprovalCodes.CandidateHashMismatch);
        Assert.Equal(0, external.ConsumeCalls);
        AssertStoppedBeforeRebuild(backend);
        AssertSimulatedEvidence(response);
    }

    [Fact]
    public async Task SourceProjectChangedDuringAsynchronousReviewStopsBeforeConsumptionAndRebuild()
    {
        await using var host = new Host();
        var backend = new FailOriginalMockBackend();
        var external = new TestOnlyConsumingApprovalVerifier();
        var workflow = new EngineeringBuildRepairWorkflow(backend, new(Target), repair: Repair,
            projectStore: host.Projects, approvalVerifier: new(external), requestApproval: async (facts, _, token) =>
            {
                var submission = Submission(facts);
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                string projectPath = Path.Combine(host.ProjectRoot, host.Source.Artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                string original = await File.ReadAllTextAsync(projectPath, token);
                Assert.Contains("Bound repair workflow", original);
                await File.WriteAllTextAsync(projectPath, original.Replace("Bound repair workflow", "Changed during external review", StringComparison.Ordinal), token);
                return submission;
            });

        JsonElement response = await host.Run(workflow);
        Assert.Equal("not_built", response.GetProperty("status").GetString());
        Assert.False(response.GetProperty("lifecycleCompleted").GetBoolean());
        Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), value => value.GetProperty("code").GetString() == "E_PROJECT_CONFLICT");
        Assert.Equal(0, external.ConsumeCalls);
        AssertStoppedBeforeRebuild(backend);
        Assert.NotEqual(host.Source.Artifact.Sha256, host.Projects.ReadProjectSnapshot(host.Request.Project.ProjectId).Artifact.Sha256);
        AssertSimulatedEvidence(response);
    }

    [Fact]
    public async Task SourceProjectDeletedDuringReviewRemainsMissingAndPreservesTheStoreError()
    {
        await using var host = new Host();
        var backend = new FailOriginalMockBackend();
        var external = new TestOnlyConsumingApprovalVerifier();
        string projectPath = Path.Combine(host.ProjectRoot, host.Source.Artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        var workflow = new EngineeringBuildRepairWorkflow(backend, new(Target), repair: Repair,
            projectStore: host.Projects, approvalVerifier: new(external), requestApproval: async (facts, _, token) =>
            {
                var submission = Submission(facts);
                await Task.Yield();
                token.ThrowIfCancellationRequested();
                File.Delete(projectPath);
                return submission;
            });

        JsonElement response = await host.Run(workflow);

        Assert.Equal("not_built", response.GetProperty("status").GetString());
        Assert.False(response.GetProperty("lifecycleCompleted").GetBoolean());
        Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), value => value.GetProperty("code").GetString() == "E_PROJECT_NOT_FOUND");
        Assert.False(File.Exists(projectPath));
        Assert.Equal(0, external.ConsumeCalls);
        AssertStoppedBeforeRebuild(backend);
        AssertSimulatedEvidence(response);
    }

    [Fact]
    public async Task ExpiredBindingIsRejectedBeforeCallingTheExternalConsumer()
    {
        await using var host = new Host();
        var backend = new FailOriginalMockBackend();
        var external = new TestOnlyConsumingApprovalVerifier();
        var workflow = new EngineeringBuildRepairWorkflow(backend, new(Target), repair: Repair,
            projectStore: host.Projects, approvalVerifier: new(external), requestApproval: (facts, _, _) =>
                Task.FromResult<EngineeringRepairApprovalSubmission?>(Submission(facts, expired: true)));
        JsonElement response = await host.Run(workflow);
        AssertDenied(response, EngineeringRepairApprovalCodes.BindingExpired);
        Assert.Equal(0, external.ConsumeCalls);
        AssertStoppedBeforeRebuild(backend);
    }

    [Fact]
    public async Task AConsumedApprovalCannotBeReplayedByAnotherDurableJob()
    {
        await using var host = new Host();
        var backend = new FailOriginalMockBackend();
        var external = new TestOnlyConsumingApprovalVerifier();
        EngineeringRepairApprovalSubmission? approved = null;
        var workflow = new EngineeringBuildRepairWorkflow(backend, new(Target), repair: Repair,
            projectStore: host.Projects, approvalVerifier: new(external), requestApproval: (facts, _, _) =>
                Task.FromResult<EngineeringRepairApprovalSubmission?>(approved ??= Submission(facts)));
        JsonElement first = await host.Run(workflow);
        Assert.Equal("completed", first.GetProperty("status").GetString());
        JsonElement replayed = await host.Run(workflow);
        AssertDenied(replayed, EngineeringRepairApprovalCodes.ApprovalReplayed);
        Assert.Equal(2, external.ConsumeCalls);
        Assert.Single(external.ConsumedIds);
        Assert.Equal(3, backend.BuildCalls);
        Assert.Equal(1, backend.SaveCalls);
        Assert.Equal(1, backend.ExportCalls);
    }

    [Fact]
    public async Task UnconfiguredExternalVerifierFailsClosedEvenWithMatchingHashBinding()
    {
        await using var host = new Host();
        var backend = new FailOriginalMockBackend();
        var workflow = new EngineeringBuildRepairWorkflow(backend, new(Target), repair: Repair,
            projectStore: host.Projects, approvalVerifier: new(new ApprovalBindingVerifier()), requestApproval: (facts, _, _) =>
                Task.FromResult<EngineeringRepairApprovalSubmission?>(Submission(facts)));
        JsonElement response = await host.Run(workflow);
        AssertDenied(response, EngineeringRepairApprovalCodes.ApprovalVerifierRejected);
        AssertStoppedBeforeRebuild(backend);
    }

    [Fact]
    public async Task FakeNativeCapabilityBoundaryNeverCallsTheLegacyBooleanApprovalHook()
    {
        await using var host = new Host();
        // These fabricated flags exercise the native authorization branch only. They do not
        // represent a local installation, native project or actual compiler invocation.
        var backend = new FailOriginalMockBackend(fakeNativeBoundary: true);
        int legacyCalls = 0;
        var workflow = new EngineeringBuildRepairWorkflow(backend, new(Target), repair: Repair,
            approve: (_, _, _) => { legacyCalls++; return Task.FromResult(true); }, projectStore: host.Projects);
        JsonElement response = await host.Run(workflow);
        Assert.Equal("approval_required", response.GetProperty("status").GetString());
        Assert.Equal("external_binding_required", response.GetProperty("approvalVerification").GetProperty("mode").GetString());
        Assert.Equal(0, legacyCalls);
        AssertStoppedBeforeRebuild(backend);
        Assert.False(response.GetProperty("nativeVendorArtifactGenerated").GetBoolean());
        Assert.Equal("not_run", response.GetProperty("vendorCompile").GetProperty("status").GetString());
        Assert.True(response.GetProperty("diffArtifactsPersisted").GetBoolean());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ConstructorRejectsPartialBoundApprovalConfiguration(int missing)
    {
        await using var host = new Host();
        var verifier = new EngineeringRepairApprovalBindingVerifier(new TestOnlyConsumingApprovalVerifier());
        Func<EngineeringRepairApprovalFacts, BuildRepairDiff, CancellationToken, Task<EngineeringRepairApprovalSubmission?>> provider =
            (facts, _, _) => Task.FromResult<EngineeringRepairApprovalSubmission?>(Submission(facts));
        Assert.Throws<ArgumentException>(() => new EngineeringBuildRepairWorkflow(new FailOriginalMockBackend(), new(Target),
            projectStore: missing == 2 ? null : host.Projects,
            approvalVerifier: missing == 0 ? null : verifier,
            requestApproval: missing == 1 ? null : provider));
    }

    private static EngineeringRepairApprovalSubmission Submission(EngineeringRepairApprovalFacts facts, string? wrongCandidateHash = null, bool expired = false)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        EngineeringRepairApprovalBinding binding = EngineeringRepairApprovalBinding.Create(
            facts.ProjectId, facts.Target, facts.SourceProjectSha256, facts.SourceProgramSha256,
            wrongCandidateHash ?? facts.CandidateProgramSha256, facts.DiffSha256,
            facts.RepairRound, facts.MaxRepairRounds, "test-only-approval-1", "reviewer@example.test",
            now.AddMinutes(-2), expired ? now.AddMinutes(-1) : now.AddMinutes(5));
        return new(binding, binding.ToApprovalBindingProjection("test-only-nonce", "test-only-fake-external-signature"));
    }

    private static Task<BuildRepairProposal?> Repair(LadderProgram _, IReadOnlyList<BuildRepairDiagnostic> diagnostics, int round, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Assert.Equal(1, round);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Code == "E_TEST_ONLY_ORIGINAL_BUILD" && diagnostic.IsActionable);
        return Task.FromResult<BuildRepairProposal?>(new(Program(LadderElementKind.NormallyClosedContact), "Invert contact", false));
    }

    private static void AssertDenied(JsonElement response, string code)
    {
        Assert.Equal("not_built", response.GetProperty("status").GetString());
        Assert.False(response.GetProperty("lifecycleCompleted").GetBoolean());
        JsonElement decision = Assert.Single(response.GetProperty("approvalVerification").GetProperty("decisions").EnumerateArray());
        Assert.False(decision.GetProperty("isAuthorized").GetBoolean());
        Assert.False(decision.GetProperty("consumed").GetBoolean());
        Assert.Equal(code, decision.GetProperty("reasonCode").GetString());
        Assert.False(Assert.Single(response.GetProperty("repair").GetProperty("diffs").EnumerateArray()).GetProperty("applied").GetBoolean());
    }
    private static void AssertStoppedBeforeRebuild(FailOriginalMockBackend backend)
    {
        Assert.Equal(1, backend.BuildCalls);
        Assert.Single(backend.Workspaces);
        Assert.Equal(0, backend.SaveCalls);
        Assert.Equal(0, backend.ReopenCalls);
        Assert.Equal(0, backend.ExportCalls);
    }
    private static void AssertSimulatedEvidence(JsonElement response)
    {
        Assert.True(response.GetProperty("isSimulation").GetBoolean());
        Assert.False(response.GetProperty("nativeVendorArtifactGenerated").GetBoolean());
        Assert.Equal("not_run", response.GetProperty("vendorCompile").GetProperty("status").GetString());
        Assert.False(response.GetProperty("vendorCompile").GetProperty("executed").GetBoolean());
    }

    private static LadderProgram Program(LadderElementKind contact = LadderElementKind.NormallyOpenContact) => new()
    {
        ProgramId = "MAIN", Networks = [new LadderNetwork
        {
            Id = "N1", Nodes = new List<LadderNode>
            {
                new() { Id = "left", Kind = LadderElementKind.PowerRailLeft },
                new() { Id = "contact", Kind = contact, Variable = "Start" },
                new() { Id = "coil", Kind = LadderElementKind.OutputCoil, Variable = "Run" },
                new() { Id = "right", Kind = LadderElementKind.PowerRailRight }
            },
            Connections = [new("w1", "left", "out", "contact", "in"), new("w2", "contact", "out", "coil", "in"), new("w3", "coil", "out", "right", "in")]
        }]
    };

    private sealed class Host : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "plcmcp-bound-repair-" + Guid.NewGuid().ToString("N"));
        private EngineeringWorkflowJobExecutor? _executor;
        public string ProjectRoot => Path.Combine(_root, "projects");
        public EngineeringProjectArtifactStore Projects { get; }
        public PersistedEngineeringProject Source { get; }
        public EngineeringBuildRepairWorkflowRequest Request { get; }
        public Host()
        {
            Projects = new(ProjectRoot);
            var project = new EngineeringProject
            {
                ProjectId = "bound-repair", Name = "Bound repair workflow", Vendor = Target.Vendor,
                ProductLine = Target.ProductLine, CpuModel = Target.CpuModel, EngineeringSoftware = new(Target.IdeName, Target.IdeVersion),
                Variables = [new() { Symbol = "Start", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input },
                    new() { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output }]
            };
            Source = Projects.SaveProject(project);
            Request = new(project, Program(), Target, "copy");
        }
        public async Task<JsonElement> Run(EngineeringBuildRepairWorkflow workflow)
        {
            _executor ??= new(new EngineeringWorkflowJobStore(Path.Combine(_root, "jobs")), Path.Combine(_root, "responses"), workflow.Operation);
            EngineeringWorkflowJob job = _executor.Start(EngineeringBuildRepairWorkflow.WorkflowKind, Request.Project.ProjectId, EngineeringJson.Serialize(Request));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                EngineeringWorkflowJobExecutionSnapshot snapshot = _executor.Get(job.JobId)!;
                if (snapshot.Job.State is EngineeringWorkflowJobState.Succeeded or EngineeringWorkflowJobState.Failed
                    or EngineeringWorkflowJobState.Cancelled or EngineeringWorkflowJobState.TimedOut)
                {
                    Assert.Equal(EngineeringWorkflowJobState.Succeeded, snapshot.Job.State);
                    Assert.NotNull(snapshot.ResponseJson);
                    using JsonDocument response = JsonDocument.Parse(snapshot.ResponseJson!);
                    return response.RootElement.Clone();
                }
                await Task.Delay(10, timeout.Token);
            }
        }
        public async ValueTask DisposeAsync()
        {
            if (_executor is not null) await _executor.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FailOriginalMockBackend(bool fakeNativeBoundary = false) : ILadderEngineeringBackend
    {
        private readonly MockLadderEngineeringBackend _mock = new(Target);
        private readonly Dictionary<string, LadderElementKind> _contactByWorkspace = new(StringComparer.Ordinal);
        public string Name => "TEST-ONLY-MOCK-backend";
        public PlcVendor Vendor => Target.Vendor;
        public List<string> Workspaces { get; } = [];
        public int BuildCalls { get; private set; }
        public int SaveCalls { get; private set; }
        public int ReopenCalls { get; private set; }
        public int ExportCalls { get; private set; }
        public async Task<BackendCapabilityReport> GetCapabilitiesAsync(EngineeringTarget target, CancellationToken token = default)
        {
            BackendCapabilityReport report = await _mock.GetCapabilitiesAsync(target, token);
            return fakeNativeBoundary ? report with { IsSimulation = false, LocalInstallationChecked = true, NativeLadderVerified = true } : report;
        }
        public async Task<BackendArtifactResult> GenerateProjectAsync(LadderBackendProjectRequest request, CancellationToken token = default)
        {
            Workspaces.Add(request.Workspace);
            _contactByWorkspace[request.Workspace] = request.Program.Networks[0].Nodes.Single(node => node.Id == "contact").Kind;
            BackendArtifactResult result = await _mock.GenerateProjectAsync(request, token);
            return fakeNativeBoundary ? result with { IsSimulation = false } : result;
        }
        public Task<BackendBuildResult> BuildAsync(string workspace, CancellationToken token = default)
        {
            BuildCalls++;
            if (_contactByWorkspace[workspace] == LadderElementKind.NormallyOpenContact)
                return Task.FromResult(new BackendBuildResult(new(false,
                    [new("test-build", "E_TEST_ONLY_ORIGINAL_BUILD", "Injected test failure; no vendor compiler is called.", IsActionable: true)]),
                    CapabilityStatus.Experimental, !fakeNativeBoundary, false, Array.Empty<WorkerArtifactDescriptor>()));
            return _mock.BuildAsync(workspace, token);
        }
        public Task<BackendArtifactResult> SaveProjectAsync(string workspace, CancellationToken token = default) { SaveCalls++; return _mock.SaveProjectAsync(workspace, token); }
        public Task<BackendArtifactResult> ReopenProjectAsync(string workspace, CancellationToken token = default) { ReopenCalls++; return _mock.ReopenProjectAsync(workspace, token); }
        public Task<BackendArtifactResult> ExportProjectAsync(string workspace, CancellationToken token = default) { ExportCalls++; return _mock.ExportProjectAsync(workspace, token); }
    }

    /// <summary>Explicit external-identity test double. It is never wired into production DI.</summary>
    private sealed class TestOnlyConsumingApprovalVerifier : IApprovalBindingVerifier
    {
        public HashSet<string> ConsumedIds { get; } = new(StringComparer.Ordinal);
        public int ConsumeCalls { get; private set; }
        public ApprovalVerificationResult Verify(ApprovalBinding? binding, string expectedTargetId, string expectedActionKind, string expectedProjectHash, DateTimeOffset? asOfUtc = null)
            => throw new InvalidOperationException("A dry-run precheck must never authorize a workflow repair.");
        public ValueTask<ApprovalVerificationResult> VerifyAndConsumeAsync(ApprovalBinding? binding, string expectedTargetId, string expectedActionKind,
            string expectedProjectHash, DateTimeOffset? asOfUtc = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConsumeCalls++;
            Assert.NotNull(binding);
            Assert.Equal(expectedTargetId, binding.TargetId);
            Assert.Equal(expectedActionKind, binding.ActionKind);
            Assert.Equal(expectedProjectHash, binding.ProjectHash);
            bool fresh = ConsumedIds.Add(binding.ApprovalId);
            return ValueTask.FromResult(new ApprovalVerificationResult(fresh,
                fresh ? null : "Test approval has already been consumed.", true, "TEST-ONLY-external-identity-double", fresh, false));
        }
    }
}
