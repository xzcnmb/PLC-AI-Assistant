using System.Text;
using System.Text.Json;
using PlcMcp.Server.Governance;

namespace PlcMcp.Tests;

public sealed class EngineeringWorkflowJobStoreTests
{
    [Fact]
    public async Task CompleteJob_RechecksDeadlineAtFinalStateTransition()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringWorkflowJobStore(root);
            EngineeringWorkflowJob job = store.CreateJob("deadline", "guarded", timeoutMs: 1);
            store.StartJob(job.JobId);
            await Task.Delay(30);

            Assert.Throws<TimeoutException>(() => store.CompleteJob(job.JobId));
            Assert.Equal(EngineeringWorkflowJobState.Running, store.GetJob(job.JobId)!.State);
            EngineeringWorkflowJob timedOut = store.TimeoutJob(job.JobId);
            Assert.Equal(EngineeringWorkflowJobState.TimedOut, timedOut.State);
            Assert.Equal("timed_out", timedOut.Events[^1].Type);
            Assert.Throws<EngineeringWorkflowJobStoreException>(() => store.CompleteJob(job.JobId));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void CreateJob_PersistsPendingJobWithDeterministicBoundedEventEnvelope()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringWorkflowJobStore(root);
            EngineeringWorkflowJob created = store.CreateJob("Run-Tests", "project-1");

            Assert.True(EngineeringWorkflowJobStore.IsValidJobId(created.JobId));
            Assert.Equal("run-tests", created.WorkflowKind);
            Assert.Equal("project-1", created.ProjectId);
            Assert.Equal(EngineeringWorkflowJobState.Pending, created.State);
            Assert.Equal(0, created.ProgressPercent);
            Assert.Single(created.Events);
            Assert.Equal("created", created.Events[0].Type);

            byte[] firstRead = File.ReadAllBytes(Path.Combine(root, created.JobId + ".json"));
            EngineeringWorkflowJob? reloaded = new EngineeringWorkflowJobStore(root).GetJob(created.JobId);
            byte[] secondRead = File.ReadAllBytes(Path.Combine(root, created.JobId + ".json"));
            Assert.NotNull(reloaded);
            Assert.Equal(created.JobId, reloaded!.JobId);
            Assert.Equal(created.State, reloaded.State);
            Assert.Equal(created.Events, reloaded.Events);
            Assert.Equal(firstRead, secondRead);

            using JsonDocument doc = JsonDocument.Parse(firstRead);
            Assert.Equal("pending", doc.RootElement.GetProperty("state").GetString());
            Assert.Equal("run-tests", doc.RootElement.GetProperty("workflowKind").GetString());
            Assert.True(firstRead.Length < EngineeringWorkflowJobStore.MaxJobFileBytes);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void Lifecycle_TracksProgressAndTerminalStateWithoutAllowingRegression()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringWorkflowJobStore(root);
            EngineeringWorkflowJob created = store.CreateJob("simulate", "project-2");
            EngineeringWorkflowJob running = store.StartJob(created.JobId);
            Assert.Equal(EngineeringWorkflowJobState.Running, running.State);
            Assert.NotNull(running.StartedAt);

            EngineeringWorkflowJob progress = store.ReportProgress(created.JobId, 45, "Simulation completed 45 percent.");
            Assert.Equal(45, progress.ProgressPercent);
            Assert.Equal(3, progress.Events.Count);
            Assert.Equal(3, progress.Events[^1].Sequence);

            EngineeringWorkflowJobStoreException regression = Assert.Throws<EngineeringWorkflowJobStoreException>(
                () => store.ReportProgress(created.JobId, 44, "Invalid regression."));
            Assert.Equal("E_JOB_PROGRESS_REGRESSION", regression.Code);

            EngineeringWorkflowJob completed = store.CompleteJob(created.JobId);
            Assert.Equal(EngineeringWorkflowJobState.Succeeded, completed.State);
            Assert.Equal(100, completed.ProgressPercent);
            Assert.NotNull(completed.CompletedAt);
            Assert.Equal(4, completed.Events.Count);

            EngineeringWorkflowJob reloaded = Assert.IsType<EngineeringWorkflowJob>(new EngineeringWorkflowJobStore(root).GetJob(created.JobId));
            Assert.Equal(completed.JobId, reloaded.JobId);
            Assert.Equal(completed.State, reloaded.State);
            Assert.Equal(completed.Events, reloaded.Events);
            EngineeringWorkflowJobStoreException terminal = Assert.Throws<EngineeringWorkflowJobStoreException>(() => store.CancelJob(created.JobId));
            Assert.Equal("E_JOB_STATE", terminal.Code);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void CancelJob_AllowsPendingOrRunningButIsTerminal()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringWorkflowJobStore(root);
            EngineeringWorkflowJob pending = store.CreateJob("generate-ladder", "project-3");
            EngineeringWorkflowJob cancelledPending = store.CancelJob(pending.JobId);
            Assert.Equal(EngineeringWorkflowJobState.Cancelled, cancelledPending.State);
            Assert.NotNull(cancelledPending.CompletedAt);

            EngineeringWorkflowJob running = store.CreateJob("generate-st", "project-3");
            store.StartJob(running.JobId);
            EngineeringWorkflowJob cancelledRunning = store.CancelJob(running.JobId, "Operator requested cancellation.");
            Assert.Equal(EngineeringWorkflowJobState.Cancelled, cancelledRunning.State);
            Assert.Equal("Operator requested cancellation.", cancelledRunning.Events[^1].Message);
            Assert.Throws<EngineeringWorkflowJobStoreException>(() => store.StartJob(running.JobId));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void FailJob_PersistsBoundedErrorAndEvent()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringWorkflowJobStore(root);
            EngineeringWorkflowJob job = store.CreateJob("build", "project-4");
            EngineeringWorkflowJob failed = store.FailJob(job.JobId, "Backend unavailable.");

            Assert.Equal(EngineeringWorkflowJobState.Failed, failed.State);
            Assert.Equal("Backend unavailable.", failed.Error);
            Assert.Equal("failed", failed.Events[^1].Type);
            Assert.Equal("Backend unavailable.", failed.Events[^1].Message);
            Assert.Throws<EngineeringWorkflowJobStoreException>(() => store.ReportProgress(job.JobId, 10, "late update"));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void ProjectQuery_IsScopedAndBounded()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringWorkflowJobStore(root);
            store.CreateJob("run-tests", "project-a");
            store.CreateJob("run-tests", "project-b");
            store.CreateJob("run-tests", "project-a");

            Assert.Equal(2, store.GetJobs("project-a").Count);
            Assert.Single(store.GetJobs("project-b"));
            Assert.Throws<ArgumentOutOfRangeException>(() => store.GetJobs("project-a", 501));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task MultipleInstances_CanCreateAndMutateIndependentJobsConcurrently()
    {
        string root = CreateTempRoot();
        try
        {
            const int count = 12;
            await Task.WhenAll(Enumerable.Range(0, count).Select(async index =>
            {
                var store = new EngineeringWorkflowJobStore(root);
                EngineeringWorkflowJob job = store.CreateJob("scenario-test", "project-concurrent");
                store.StartJob(job.JobId);
                store.ReportProgress(job.JobId, 50, $"Halfway {index}.");
                store.CompleteJob(job.JobId);
                await Task.Yield();
            }));

            var verifier = new EngineeringWorkflowJobStore(root);
            IReadOnlyList<EngineeringWorkflowJob> jobs = verifier.GetJobs("project-concurrent", 100);
            Assert.Equal(count, jobs.Count);
            Assert.All(jobs, job =>
            {
                Assert.Equal(EngineeringWorkflowJobState.Succeeded, job.State);
                Assert.Equal(100, job.ProgressPercent);
                Assert.Equal(4, job.Events.Count);
            });
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void InvalidInputsAndCorruptRecordsFailClosed()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringWorkflowJobStore(root);
            Assert.Throws<EngineeringWorkflowJobStoreException>(() => store.CreateJob("../unsafe", "project"));
            Assert.Throws<EngineeringWorkflowJobStoreException>(() => store.CreateJob("workflow", new string('p', EngineeringWorkflowJobStore.MaxProjectIdChars + 1)));
            Assert.Throws<EngineeringWorkflowJobStoreException>(() => store.StartJob("engjob_../../unsafe"));

            EngineeringWorkflowJob job = store.CreateJob("valid", "project");
            File.WriteAllText(Path.Combine(root, job.JobId + ".json"), "{broken", Encoding.UTF8);
            EngineeringWorkflowJobStoreException corrupt = Assert.Throws<EngineeringWorkflowJobStoreException>(() => store.GetJob(job.JobId));
            Assert.Equal("E_JOB_CORRUPT", corrupt.Code);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void ProgressAndEventBudgetsAreEnforced()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringWorkflowJobStore(root);
            EngineeringWorkflowJob job = store.CreateJob("test", "project");
            store.StartJob(job.JobId);
            Assert.Throws<EngineeringWorkflowJobStoreException>(() => store.ReportProgress(job.JobId, 101, "too high"));
            Assert.Throws<EngineeringWorkflowJobStoreException>(() => store.ReportProgress(job.JobId, 1, new string('x', EngineeringWorkflowJobStore.MaxEventMessageChars + 1)));

            for (int index = 0; index < EngineeringWorkflowJobStore.MaxEventsPerJob - 3; index++)
                store.ReportProgress(job.JobId, 0, $"event-{index}");

            EngineeringWorkflowJobStoreException overBudget = Assert.Throws<EngineeringWorkflowJobStoreException>(
                () => store.ReportProgress(job.JobId, 0, "event-over-budget"));
            Assert.Equal("E_JOB_EVENT_BUDGET", overBudget.Code);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private static string CreateTempRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_workflow_jobs_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteTempRoot(string root)
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
