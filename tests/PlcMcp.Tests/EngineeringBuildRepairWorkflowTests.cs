using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Vendors.Abstractions;
using PlcMcp.Engineering.Workers.External;
using PlcMcp.Server.Governance;

namespace PlcMcp.Tests;

public sealed class EngineeringBuildRepairWorkflowTests
{
    private static readonly EngineeringTarget Target = new(PlcVendor.Generic, "mock-line", "mock-cpu", "Mock IDE", "1.0", "1.0");

    [Fact]
    public async Task ExecutorPersistsMockLifecycleEvidenceAndValidatesResponseHashAfterRestart()
    {
        var backend = new RecordingBackend();
        var workflow = new EngineeringBuildRepairWorkflow(backend, new(Target));
        await using var host = new TestHost(workflow);
        EngineeringBuildRepairWorkflowRequest request = Request();
        string requestJson = EngineeringJson.Serialize(request);
        EngineeringWorkflowJob job = host.Executor.Start(EngineeringBuildRepairWorkflow.WorkflowKind, request.Project.ProjectId, requestJson);
        EngineeringWorkflowJobExecutionSnapshot snapshot = await WaitForTerminalAsync(host.Executor, job.JobId);

        Assert.Equal(EngineeringWorkflowJobState.Succeeded, snapshot.Job.State);
        Assert.NotNull(snapshot.ResponseJson);
        using JsonDocument response = JsonDocument.Parse(snapshot.ResponseJson!);
        JsonElement root = response.RootElement;
        Assert.Equal("completed", root.GetProperty("status").GetString());
        Assert.True(root.GetProperty("lifecycleCompleted").GetBoolean());
        AssertMockEvidence(root);
        Assert.Equal(new[] { "generate", "build", "save", "reopen", "export" },
            root.GetProperty("lifecycle").EnumerateArray().Select(stage => stage.GetProperty("stage").GetString()).ToArray());
        Assert.All(root.GetProperty("lifecycle").EnumerateArray(), stage =>
        {
            Assert.True(stage.GetProperty("success").GetBoolean());
            Assert.True(stage.GetProperty("isSimulation").GetBoolean());
            Assert.False(stage.GetProperty("persisted").GetBoolean());
        });
        JsonElement artifact = Assert.Single(root.GetProperty("artifacts").EnumerateArray());
        Assert.Equal("mock-ladder-project-json", artifact.GetProperty("artifactType").GetString());
        Assert.Equal(64, artifact.GetProperty("sha256").GetString()!.Length);
        Assert.Equal(Hash(EngineeringJson.Serialize(request.Program)), root.GetProperty("sourceProgramSha256").GetString());
        Assert.Equal(root.GetProperty("sourceProgramSha256").GetString(), root.GetProperty("resultProgramSha256").GetString());
        Assert.Equal(Hash(requestJson), snapshot.Job.SourceHash);
        Assert.Equal(Hash(snapshot.ResponseJson!), snapshot.ResponseSha256);
        Assert.Equal(snapshot.ResponseSha256, snapshot.Job.ResultHash);

        string responsePath = Path.Combine(host.ResponseRoot, job.JobId + ".response.json");
        using (JsonDocument envelope = JsonDocument.Parse(await File.ReadAllBytesAsync(responsePath)))
        {
            Assert.Equal(snapshot.ResponseSha256, envelope.RootElement.GetProperty("sha256").GetString());
            Assert.Equal(snapshot.ResponseJson, envelope.RootElement.GetProperty("content").GetString());
        }
        await host.Executor.DisposeAsync();
        await using var recovered = new EngineeringWorkflowJobExecutor(
            new EngineeringWorkflowJobStore(host.JobRoot), host.ResponseRoot,
            (_, _) => throw new InvalidOperationException("Completed workflows must not be rerun during recovery."));
        EngineeringWorkflowJobExecutionSnapshot restored = recovered.Get(job.JobId)!;
        Assert.Equal(snapshot.ResponseJson, restored.ResponseJson);
        Assert.Equal(snapshot.ResponseSha256, restored.ResponseSha256);
        Assert.Equal(1, backend.BuildCalls);
        Assert.Contains(snapshot.Job.Events, item => item.Type == "progress");
    }

    [Fact]
    public async Task StaticFailurePreventsGenerateBuildAndRepair()
    {
        var backend = new RecordingBackend();
        int repairCalls = 0;
        var workflow = new EngineeringBuildRepairWorkflow(backend, new(Target), repair: (_, _, _, _) =>
        {
            Interlocked.Increment(ref repairCalls);
            return Task.FromResult<BuildRepairProposal?>(null);
        });
        await using var host = new TestHost(workflow);
        EngineeringBuildRepairWorkflowRequest request = Request(duplicateAddresses: true);
        JsonElement response = await host.RunAsync(request);

        Assert.Equal("not_built", response.GetProperty("status").GetString());
        Assert.False(response.GetProperty("lifecycleCompleted").GetBoolean());
        Assert.Equal("StaticAnalysisFailed", response.GetProperty("repair").GetProperty("stopReason").GetString());
        Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), diagnostic =>
            diagnostic.GetProperty("code").GetString() == "E_STATIC_DUPLICATE_ADDRESS");
        Assert.Empty(response.GetProperty("lifecycle").EnumerateArray());
        Assert.Equal(0, backend.GenerateCalls);
        Assert.Equal(0, backend.BuildCalls);
        Assert.Equal(0, repairCalls);
        AssertMockEvidence(response);
    }

    [Fact]
    public async Task SemanticRepairWithoutApprovalCallbackStopsWithUnappliedDiff()
    {
        var backend = new RecordingBackend(failFirstBuild: true);
        var workflow = new EngineeringBuildRepairWorkflow(backend, new(Target), repair: ProposeSemanticChangeAsync);
        await using var host = new TestHost(workflow);
        JsonElement response = await host.RunAsync(Request());

        Assert.Equal("approval_required", response.GetProperty("status").GetString());
        Assert.False(response.GetProperty("lifecycleCompleted").GetBoolean());
        Assert.Equal("EngineerApprovalRequired", response.GetProperty("repair").GetProperty("stopReason").GetString());
        JsonElement diff = Assert.Single(response.GetProperty("repair").GetProperty("diffs").EnumerateArray());
        Assert.True(diff.GetProperty("isSemanticChange").GetBoolean());
        Assert.True(diff.GetProperty("approvalRequired").GetBoolean());
        Assert.True(diff.GetProperty("validationPassed").GetBoolean());
        Assert.False(diff.GetProperty("applied").GetBoolean());
        Assert.Contains("NormallyClosedContact", diff.GetProperty("afterJson").GetString(), StringComparison.Ordinal);
        Assert.Equal(response.GetProperty("sourceProgramSha256").GetString(), response.GetProperty("resultProgramSha256").GetString());
        Assert.Equal(1, backend.BuildCalls);
        Assert.Equal(0, backend.SaveCalls);
        Assert.Equal(0, backend.ExportCalls);
        AssertMockEvidence(response);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SemanticRepairRequiresExplicitHostApprovalAndGetsFreshCopyForRebuild(bool approve)
    {
        var backend = new RecordingBackend(failFirstBuild: true);
        int approvalCalls = 0;
        var workflow = new EngineeringBuildRepairWorkflow(backend, new(Target), repair: ProposeSemanticChangeAsync,
            approve: (_, diff, token) =>
            {
                token.ThrowIfCancellationRequested();
                Assert.True(diff.IsSemanticChange);
                Assert.False(diff.Applied);
                Interlocked.Increment(ref approvalCalls);
                return Task.FromResult(approve);
            });
        await using var host = new TestHost(workflow);
        JsonElement response = await host.RunAsync(Request());

        Assert.Equal(1, approvalCalls);
        JsonElement diff = Assert.Single(response.GetProperty("repair").GetProperty("diffs").EnumerateArray());
        Assert.Equal(approve, diff.GetProperty("applied").GetBoolean());
        Assert.Equal(approve ? "completed" : "not_built", response.GetProperty("status").GetString());
        Assert.Equal(approve, response.GetProperty("lifecycleCompleted").GetBoolean());
        Assert.Equal(approve ? "BuildSucceeded" : "EngineerApprovalRejected", response.GetProperty("repair").GetProperty("stopReason").GetString());
        Assert.Equal(approve ? 2 : 1, backend.BuildCalls);
        Assert.Equal(approve ? 2 : 1, backend.GeneratedWorkspaces.Count);
        Assert.Equal(backend.GeneratedWorkspaces.Count, backend.GeneratedWorkspaces.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(approve ? 1 : 0, backend.SaveCalls);
        Assert.Equal(approve ? 1 : 0, backend.ExportCalls);
        Assert.Equal(approve, response.GetProperty("sourceProgramSha256").GetString() != response.GetProperty("resultProgramSha256").GetString());
        AssertMockEvidence(response);
    }

    [Fact]
    public async Task CancellingActiveBuildPersistsCancelledJobAndStopsLaterLifecycleWithoutResponse()
    {
        var backend = new RecordingBackend(blockBuild: true);
        var workflow = new EngineeringBuildRepairWorkflow(backend, new(Target));
        await using var host = new TestHost(workflow);
        EngineeringBuildRepairWorkflowRequest request = Request();
        EngineeringWorkflowJob job = host.Executor.Start(EngineeringBuildRepairWorkflow.WorkflowKind,
            request.Project.ProjectId, EngineeringJson.Serialize(request));
        await backend.BuildEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        host.Executor.Cancel(job.JobId);
        await backend.BuildCancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        EngineeringWorkflowJobExecutionSnapshot cancelled = await WaitForTerminalAsync(host.Executor, job.JobId);

        Assert.Equal(EngineeringWorkflowJobState.Cancelled, cancelled.Job.State);
        Assert.Null(cancelled.ResponseJson);
        Assert.Null(cancelled.ResponseSha256);
        Assert.Null(cancelled.Job.ResultHash);
        Assert.Equal(1, backend.BuildCalls);
        Assert.Equal(0, backend.SaveCalls);
        Assert.Equal(0, backend.ReopenCalls);
        Assert.Equal(0, backend.ExportCalls);
        Assert.False(File.Exists(Path.Combine(host.ResponseRoot, job.JobId + ".response.json")));
        Assert.Equal(EngineeringWorkflowJobState.Cancelled, new EngineeringWorkflowJobStore(host.JobRoot).GetJob(job.JobId)!.State);
    }

    private static Task<BuildRepairProposal?> ProposeSemanticChangeAsync(
        LadderProgram program, IReadOnlyList<BuildRepairDiagnostic> diagnostics, int round, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(1, round);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Code == "E_TEST_MOCK_BUILD" && diagnostic.IsActionable);
        // The workflow must independently detect changed logic even if a provider mislabels it.
        return Task.FromResult<BuildRepairProposal?>(new(Program(LadderElementKind.NormallyClosedContact), "Invert start contact", IsSemanticChange: false));
    }

    private static void AssertMockEvidence(JsonElement response)
    {
        Assert.Equal("Simulated", response.GetProperty("capabilityStatus").GetString());
        Assert.True(response.GetProperty("isSimulation").GetBoolean());
        Assert.False(response.GetProperty("nativeVendorArtifactGenerated").GetBoolean());
        Assert.Equal("not_run", response.GetProperty("vendorCompile").GetProperty("status").GetString());
        Assert.False(response.GetProperty("vendorCompile").GetProperty("executed").GetBoolean());
        Assert.False(response.GetProperty("artifactsPersisted").GetBoolean());
        Assert.False(response.GetProperty("diffArtifactsPersisted").GetBoolean());
    }

    private static EngineeringBuildRepairWorkflowRequest Request(bool duplicateAddresses = false) => new(
        new EngineeringProject
        {
            ProjectId = "build-repair-demo", Name = "Mock build repair", Vendor = Target.Vendor,
            ProductLine = Target.ProductLine, CpuModel = Target.CpuModel,
            EngineeringSoftware = new(Target.IdeName, Target.IdeVersion),
            Variables =
            [
                new() { Symbol = "Start", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input, Address = duplicateAddresses ? "%MX0.0" : null },
                new() { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output, Address = duplicateAddresses ? "%MX0.0" : null }
            ]
        }, Program(), Target, "copy-1");

    private static LadderProgram Program(LadderElementKind contactKind = LadderElementKind.NormallyOpenContact) => new()
    {
        ProgramId = "MAIN",
        Networks =
        [new()
        {
            Id = "N1",
            Nodes =
            [
                new() { Id = "left", Kind = LadderElementKind.PowerRailLeft },
                new() { Id = "contact", Kind = contactKind, Variable = "Start" },
                new() { Id = "coil", Kind = LadderElementKind.OutputCoil, Variable = "Run" },
                new() { Id = "right", Kind = LadderElementKind.PowerRailRight }
            ],
            Connections = [new("w1", "left", "out", "contact", "in"), new("w2", "contact", "out", "coil", "in"), new("w3", "coil", "out", "right", "in")]
        }]
    };

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static async Task<EngineeringWorkflowJobExecutionSnapshot> WaitForTerminalAsync(EngineeringWorkflowJobExecutor executor, string jobId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            EngineeringWorkflowJobExecutionSnapshot snapshot = executor.Get(jobId)!;
            if (snapshot.Job.State is EngineeringWorkflowJobState.Succeeded or EngineeringWorkflowJobState.Failed
                or EngineeringWorkflowJobState.Cancelled or EngineeringWorkflowJobState.TimedOut)
                return snapshot;
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class TestHost : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "plcmcp_build_repair_workflow_" + Guid.NewGuid().ToString("N"));
        public string JobRoot => Path.Combine(_root, "jobs");
        public string ResponseRoot => Path.Combine(_root, "responses");
        public EngineeringWorkflowJobExecutor Executor { get; }

        public TestHost(EngineeringBuildRepairWorkflow workflow)
            => Executor = new(new EngineeringWorkflowJobStore(JobRoot), ResponseRoot, workflow.Operation);

        public async Task<JsonElement> RunAsync(EngineeringBuildRepairWorkflowRequest request)
        {
            EngineeringWorkflowJob job = Executor.Start(EngineeringBuildRepairWorkflow.WorkflowKind,
                request.Project.ProjectId, EngineeringJson.Serialize(request));
            EngineeringWorkflowJobExecutionSnapshot response = await WaitForTerminalAsync(Executor, job.JobId);
            Assert.Equal(EngineeringWorkflowJobState.Succeeded, response.Job.State);
            Assert.NotNull(response.ResponseJson);
            using JsonDocument document = JsonDocument.Parse(response.ResponseJson!);
            return document.RootElement.Clone();
        }

        public async ValueTask DisposeAsync()
        {
            await Executor.DisposeAsync();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class RecordingBackend(bool failFirstBuild = false, bool blockBuild = false) : ILadderEngineeringBackend
    {
        private readonly MockLadderEngineeringBackend _mock = new(Target);
        public string Name => _mock.Name;
        public PlcVendor Vendor => _mock.Vendor;
        public int GenerateCalls { get; private set; }
        public int BuildCalls { get; private set; }
        public int SaveCalls { get; private set; }
        public int ReopenCalls { get; private set; }
        public int ExportCalls { get; private set; }
        public List<string> GeneratedWorkspaces { get; } = [];
        public TaskCompletionSource BuildEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource BuildCancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BackendCapabilityReport> GetCapabilitiesAsync(EngineeringTarget target, CancellationToken token = default)
            => _mock.GetCapabilitiesAsync(target, token);
        public Task<BackendArtifactResult> GenerateProjectAsync(LadderBackendProjectRequest request, CancellationToken token = default)
        {
            GenerateCalls++;
            GeneratedWorkspaces.Add(request.Workspace);
            return _mock.GenerateProjectAsync(request, token);
        }
        public async Task<BackendBuildResult> BuildAsync(string workspace, CancellationToken token = default)
        {
            BuildCalls++;
            BuildEntered.TrySetResult();
            if (blockBuild)
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    BuildCancellationObserved.TrySetResult();
                    throw;
                }
            }
            if (failFirstBuild && BuildCalls == 1)
                return new(new(false, [new("mock_build", "E_TEST_MOCK_BUILD", "Injected test-only actionable build failure.", IsActionable: true)]),
                    CapabilityStatus.Experimental, IsSimulation: true, VendorCompileExecuted: false, Array.Empty<WorkerArtifactDescriptor>());
            return await _mock.BuildAsync(workspace, token);
        }
        public Task<BackendArtifactResult> SaveProjectAsync(string workspace, CancellationToken token = default)
        {
            SaveCalls++;
            return _mock.SaveProjectAsync(workspace, token);
        }
        public Task<BackendArtifactResult> ReopenProjectAsync(string workspace, CancellationToken token = default)
        {
            ReopenCalls++;
            return _mock.ReopenProjectAsync(workspace, token);
        }
        public Task<BackendArtifactResult> ExportProjectAsync(string workspace, CancellationToken token = default)
        {
            ExportCalls++;
            return _mock.ExportProjectAsync(workspace, token);
        }
    }
}
