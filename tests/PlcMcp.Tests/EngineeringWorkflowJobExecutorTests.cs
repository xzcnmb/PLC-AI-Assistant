using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlcMcp.Engineering.Domain;
using PlcMcp.Server.Governance;

namespace PlcMcp.Tests;

public sealed class EngineeringWorkflowJobExecutorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArtifactCommitScope_RejectsWritesAfterTimeoutOrCancellation(bool cancel)
    {
        string root = CreateTempRoot();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var projects = new EngineeringProjectArtifactStore(Path.Combine(root, "artifacts"));
            projects.SaveProject(new EngineeringProject { ProjectId = "guarded", Name = "Guarded" });
            var store = new EngineeringWorkflowJobStore(Path.Combine(root, "jobs"));
            await using var executor = new EngineeringWorkflowJobExecutor(store, Path.Combine(root, "responses"), async (context, _) =>
            {
                using IDisposable scope = projects.BeginCommitScope(context.ArtifactCommitGate);
                entered.TrySetResult();
                await release.Task;
                try
                {
                    projects.SaveSimulationResult("guarded", "{\"late\":true}");
                    observed.TrySetResult(null);
                }
                catch (Exception error)
                {
                    observed.TrySetResult(error);
                }
                return "{}";
            });
            EngineeringWorkflowJob job = executor.Start("guarded", "guarded", "{}");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(EngineeringWorkflowJobState.Running, store.GetJob(job.JobId)!.State);
            // Exercise terminal-state commit rejection only after the worker owns its scope.
            // Deadline_PersistsTimedOutAndDiscardsLateDelegateResponse covers the real timer.
            if (cancel)
                executor.Cancel(job.JobId);
            else
                store.TimeoutJob(job.JobId);
            await WaitForSnapshotAsync(executor, job.JobId,
                state => state == (cancel ? EngineeringWorkflowJobState.Cancelled : EngineeringWorkflowJobState.TimedOut));

            release.TrySetResult();
            Exception? rejection = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(rejection is OperationCanceledException or TimeoutException, rejection?.ToString() ?? "A late artifact was accepted.");
            Assert.Single(projects.GetArtifacts("guarded"));
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "artifacts"), "*.tmp_*", SearchOption.AllDirectories));
        }
        finally
        {
            release.TrySetResult();
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task ArtifactCommitScope_RejectsExpiredDeadlineWhileJobIsStillRunning()
    {
        string root = CreateTempRoot();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            string artifactRoot = Path.Combine(root, "artifacts");
            string jobRoot = Path.Combine(root, "jobs");
            string responseRoot = Path.Combine(root, "responses");
            var projects = new EngineeringProjectArtifactStore(artifactRoot);
            projects.SaveProject(new EngineeringProject { ProjectId = "expired", Name = "Expired" });
            var store = new EngineeringWorkflowJobStore(jobRoot);
            await using var executor = new EngineeringWorkflowJobExecutor(store, responseRoot, async (context, _) =>
            {
                using IDisposable scope = projects.BeginCommitScope(context.ArtifactCommitGate);
                entered.TrySetResult();
                await release.Task;
                try
                {
                    projects.SaveSimulationResult("expired", "{\"late\":true}");
                    observed.TrySetResult(null);
                    return "{}";
                }
                catch (Exception error)
                {
                    observed.TrySetResult(error);
                    throw;
                }
            });
            EngineeringWorkflowJob job = executor.Start("expired", "expired", "{}");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            EngineeringWorkflowJob running = Assert.IsType<EngineeringWorkflowJob>(store.GetJob(job.JobId));
            Assert.Equal(EngineeringWorkflowJobState.Running, running.State);
            TimeSpan elapsed = TimeSpan.FromHours(1);
            // Shift persisted facts to exercise the commit gate's deadline check directly.
            // The executor's real WaitAsync timer is not advanced by this fixture.
            EngineeringWorkflowJob expired = running with
            {
                CreatedAt = running.CreatedAt - elapsed,
                UpdatedAt = running.UpdatedAt - elapsed,
                StartedAt = running.StartedAt - elapsed,
                DeadlineAt = running.DeadlineAt - elapsed,
                Events = running.Events.Select(item => item with { At = item.At - elapsed }).ToArray()
            };
            string path = Path.Combine(jobRoot, job.JobId + ".json");
            string temporaryPath = path + ".tmp_" + Guid.NewGuid().ToString("N");
            await File.WriteAllTextAsync(temporaryPath, EngineeringJson.Serialize(expired));
            File.Move(temporaryPath, path, overwrite: true);

            EngineeringWorkflowJob persisted = Assert.IsType<EngineeringWorkflowJob>(store.GetJob(job.JobId));
            Assert.Equal(EngineeringWorkflowJobState.Running, persisted.State);
            Assert.Equal(persisted.CreatedAt.AddMilliseconds(persisted.TimeoutMs!.Value), persisted.DeadlineAt);
            Assert.True(persisted.DeadlineAt < DateTimeOffset.UtcNow);

            release.TrySetResult();
            Assert.IsType<TimeoutException>(await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            EngineeringWorkflowJobExecutionSnapshot timedOut = await WaitForSnapshotAsync(executor, job.JobId,
                state => state == EngineeringWorkflowJobState.TimedOut);
            Assert.Null(timedOut.ResponseJson);
            Assert.Null(timedOut.Job.ResultHash);
            Assert.Single(projects.GetArtifacts("expired"));
            Assert.Empty(Directory.EnumerateFiles(root, "*.tmp_*", SearchOption.AllDirectories));
            Assert.False(File.Exists(Path.Combine(responseRoot, job.JobId + ".response.json")));
        }
        finally
        {
            release.TrySetResult();
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Deadline_PersistsTimedOutAndDiscardsLateDelegateResponse()
    {
        string root = CreateTempRoot();
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var store = new EngineeringWorkflowJobStore(Path.Combine(root, "jobs"));
            await using var executor = new EngineeringWorkflowJobExecutor(store, Path.Combine(root, "responses"), (_, _) => release.Task);
            const string request = "{\"bounded\":true}";
            EngineeringWorkflowJob job = executor.Start("deadline", "project-timeout", request, timeoutMs: 100);

            EngineeringWorkflowJobExecutionSnapshot expired = await WaitForSnapshotAsync(executor, job.JobId,
                state => state == EngineeringWorkflowJobState.TimedOut);
            Assert.Equal(100, expired.Job.TimeoutMs);
            Assert.Equal(job.CreatedAt.AddMilliseconds(100), expired.Job.DeadlineAt);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request))).ToLowerInvariant(), expired.Job.SourceHash);
            Assert.NotNull(expired.Job.CompletedAt);
            Assert.Equal("timed_out", expired.Job.Events[^1].Type);
            Assert.Null(expired.ResponseJson);
            Assert.Equal(EngineeringWorkflowJobState.TimedOut, executor.Cancel(job.JobId).Job.State);

            release.TrySetResult("{\"tooLate\":true}");
            await executor.DisposeAsync();
            EngineeringWorkflowJob reloaded = new EngineeringWorkflowJobStore(Path.Combine(root, "jobs")).GetJob(job.JobId)!;
            Assert.Equal(EngineeringWorkflowJobState.TimedOut, reloaded.State);
            Assert.Null(reloaded.ResultHash);
            Assert.False(File.Exists(Path.Combine(root, "responses", job.JobId + ".response.json")));
        }
        finally
        {
            release.TrySetResult("{}");
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(600001)]
    public async Task Start_RejectsInvalidTimeoutBeforePersistingJob(int timeoutMs)
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringWorkflowJobStore(Path.Combine(root, "jobs"));
            await using var executor = new EngineeringWorkflowJobExecutor(store, Path.Combine(root, "responses"), (_, _) => Task.FromResult("{}"));
            EngineeringWorkflowJobStoreException error = Assert.Throws<EngineeringWorkflowJobStoreException>(
                () => executor.Start("deadline", "project-timeout", "{}", timeoutMs));
            Assert.Equal("E_JOB_TIMEOUT", error.Code);
            Assert.Empty(store.GetAllJobs());
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Start_RunsDelegateReportsProgressAndPersistsHashValidatedJsonResponse()
    {
        string root = CreateTempRoot();
        string responseRoot = Path.Combine(root, "responses");
        try
        {
            var store = new EngineeringWorkflowJobStore(Path.Combine(root, "jobs"));
            int invocationCount = 0;
            const string requestJson = "{\"payload\":\"bounded input\"}";
            var executor = new EngineeringWorkflowJobExecutor(store, responseRoot, (context, _) =>
            {
                Interlocked.Increment(ref invocationCount);
                Assert.Equal("project-1", context.ProjectId);
                Assert.Equal("run-tests", context.WorkflowKind);
                Assert.Equal(requestJson, context.RequestJson);
                context.ReportProgress(50, "Halfway through test workflow.");
                return Task.FromResult("{\"passed\":true,\"count\":3}");
            });

            EngineeringWorkflowJob accepted = executor.Start("run-tests", "project-1", requestJson);
            Assert.Equal(EngineeringWorkflowJobState.Pending, accepted.State);
            EngineeringWorkflowJobExecutionSnapshot finished = await WaitForSnapshotAsync(executor, accepted.JobId);
            Assert.Equal(EngineeringWorkflowJobState.Succeeded, finished.Job.State);
            Assert.Equal(100, finished.Job.ProgressPercent);
            Assert.Equal("{\"passed\":true,\"count\":3}", finished.ResponseJson);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(finished.ResponseJson!))).ToLowerInvariant(), finished.ResponseSha256);
            Assert.Equal(finished.ResponseSha256, finished.Job.ResultHash);
            Assert.Equal(1, invocationCount);

            string responsePath = Path.Combine(responseRoot, accepted.JobId + ".response.json");
            Assert.True(File.Exists(responsePath));
            await Assert.ThrowsAsync<EngineeringWorkflowJobExecutionException>(async () =>
            {
                await using var second = new EngineeringWorkflowJobExecutor(store, responseRoot, (_, _) => Task.FromResult("{}"));
            });
            await executor.DisposeAsync();

            await using var restarted = new EngineeringWorkflowJobExecutor(store, responseRoot, (_, _) => throw new InvalidOperationException("Must not run recovered jobs."));
            EngineeringWorkflowJobExecutionSnapshot recovered = Assert.IsType<EngineeringWorkflowJobExecutionSnapshot>(restarted.Get(accepted.JobId));
            Assert.Equal(EngineeringWorkflowJobState.Succeeded, recovered.Job.State);
            Assert.Equal(finished.ResponseJson, recovered.ResponseJson);
            Assert.Equal(finished.ResponseSha256, recovered.ResponseSha256);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Cancel_CooperativelyStopsDelegateAndLeavesNoResponseArtifact()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringWorkflowJobStore(Path.Combine(root, "jobs"));
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var executor = new EngineeringWorkflowJobExecutor(store, Path.Combine(root, "responses"), async (context, cancellationToken) =>
            {
                context.ReportProgress(15, "Started cancellable work.");
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return "{}";
            });

            EngineeringWorkflowJob accepted = executor.Start("simulate", "project-cancel");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            EngineeringWorkflowJobExecutionSnapshot cancelled = executor.Cancel(accepted.JobId);
            Assert.Equal(EngineeringWorkflowJobState.Cancelled, cancelled.Job.State);

            EngineeringWorkflowJobExecutionSnapshot final = await WaitForSnapshotAsync(executor, accepted.JobId, state => state == EngineeringWorkflowJobState.Cancelled);
            Assert.Null(final.ResponseJson);
            Assert.False(File.Exists(Path.Combine(root, "responses", accepted.JobId + ".response.json")));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task OperationFailureOrInvalidJsonMarksJobFailedWithoutPersistedResponse()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringWorkflowJobStore(Path.Combine(root, "jobs"));
            await using var executor = new EngineeringWorkflowJobExecutor(store, Path.Combine(root, "responses"), (context, _) =>
            {
                if (context.ProjectId == "throws")
                    throw new InvalidOperationException("simulated delegate failure");
                return Task.FromResult("not-json");
            });

            EngineeringWorkflowJob first = executor.Start("workflow", "throws");
            EngineeringWorkflowJob second = executor.Start("workflow", "bad-json");
            EngineeringWorkflowJobExecutionSnapshot failedFirst = await WaitForSnapshotAsync(executor, first.JobId, state => state == EngineeringWorkflowJobState.Failed);
            EngineeringWorkflowJobExecutionSnapshot failedSecond = await WaitForSnapshotAsync(executor, second.JobId, state => state == EngineeringWorkflowJobState.Failed);
            Assert.Contains("simulated delegate failure", failedFirst.Job.Error, StringComparison.Ordinal);
            Assert.Contains("returned invalid JSON", failedSecond.Job.Error, StringComparison.Ordinal);
            Assert.Null(failedFirst.ResponseJson);
            Assert.Null(failedSecond.ResponseJson);
            Assert.False(File.Exists(Path.Combine(root, "responses", first.JobId + ".response.json")));
            Assert.False(File.Exists(Path.Combine(root, "responses", second.JobId + ".response.json")));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Get_DetectsTamperedOrOversizedResponseArtifacts()
    {
        string root = CreateTempRoot();
        try
        {
            string responseRoot = Path.Combine(root, "responses");
            var store = new EngineeringWorkflowJobStore(Path.Combine(root, "jobs"));
            await using var executor = new EngineeringWorkflowJobExecutor(store, responseRoot, (_, _) => Task.FromResult("{\"ok\":true}"));
            EngineeringWorkflowJob job = executor.Start("build", "project-hash");
            await WaitForSnapshotAsync(executor, job.JobId);

            string path = Path.Combine(responseRoot, job.JobId + ".response.json");
            using JsonDocument original = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
            string sha256 = original.RootElement.GetProperty("sha256").GetString()!;
            string jobId = original.RootElement.GetProperty("jobId").GetString()!;
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
            {
                schemaVersion = "1.0",
                jobId,
                sha256,
                content = "{\"tampered\":true}"
            }));
            EngineeringWorkflowJobExecutionException tampered = Assert.Throws<EngineeringWorkflowJobExecutionException>(() => executor.Get(job.JobId));
            Assert.Equal("E_JOB_RESPONSE_HASH", tampered.Code);

            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                stream.SetLength(EngineeringWorkflowJobExecutor.MaxResponseFileBytes + 1L);
            EngineeringWorkflowJobExecutionException oversized = Assert.Throws<EngineeringWorkflowJobExecutionException>(() => executor.Get(job.JobId));
            Assert.Equal("E_JOB_RESPONSE_CORRUPT", oversized.Code);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task StartupMarksPersistedPendingAndRunningJobsFailedAndRemovesStaleResponse()
    {
        string root = CreateTempRoot();
        try
        {
            string jobRoot = Path.Combine(root, "jobs");
            string responseRoot = Path.Combine(root, "responses");
            var store = new EngineeringWorkflowJobStore(jobRoot);
            EngineeringWorkflowJob pending = store.CreateJob("pending", "project-recovery");
            EngineeringWorkflowJob running = store.CreateJob("running", "project-recovery");
            store.StartJob(running.JobId);
            Directory.CreateDirectory(responseRoot);
            string staleResponse = Path.Combine(responseRoot, running.JobId + ".response.json");
            await File.WriteAllTextAsync(staleResponse, "stale");

            await using var executor = new EngineeringWorkflowJobExecutor(store, responseRoot, (_, _) => Task.FromResult("{}"));

            Assert.Equal(EngineeringWorkflowJobState.Failed, store.GetJob(pending.JobId)!.State);
            Assert.Equal(EngineeringWorkflowJobState.Failed, store.GetJob(running.JobId)!.State);
            Assert.Contains("Executor restarted", store.GetJob(running.JobId)!.Error, StringComparison.Ordinal);
            Assert.False(File.Exists(staleResponse));
            Assert.Empty(executor.Get(running.JobId)!.ResponseJson ?? string.Empty);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task CancelAndCompletionRaceEndsInOneConsistentTerminalState()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringWorkflowJobStore(Path.Combine(root, "jobs"));
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var executor = new EngineeringWorkflowJobExecutor(store, Path.Combine(root, "responses"), async (context, cancellationToken) =>
            {
                ready.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
                return "{\"done\":true}";
            });

            EngineeringWorkflowJob job = executor.Start("race", "project-race");
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task cancel = Task.Run(() => executor.Cancel(job.JobId));
            Task complete = Task.Run(() => release.TrySetResult());
            await Task.WhenAll(cancel, complete);
            EngineeringWorkflowJobExecutionSnapshot final = await WaitForSnapshotAsync(
                executor,
                job.JobId,
                state => state is EngineeringWorkflowJobState.Succeeded or EngineeringWorkflowJobState.Cancelled);

            if (final.Job.State == EngineeringWorkflowJobState.Succeeded)
            {
                Assert.Equal("{\"done\":true}", final.ResponseJson);
                Assert.NotNull(final.ResponseSha256);
            }
            else
            {
                Assert.Null(final.ResponseJson);
                Assert.False(File.Exists(Path.Combine(root, "responses", job.JobId + ".response.json")));
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Start_RejectsWorkBeyondConcurrentCapacity()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringWorkflowJobStore(Path.Combine(root, "jobs"));
            var entered = System.Threading.Channels.Channel.CreateBounded<bool>(new System.Threading.Channels.BoundedChannelOptions(EngineeringWorkflowJobExecutor.MaxConcurrentJobs)
            {
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var executor = new EngineeringWorkflowJobExecutor(store, Path.Combine(root, "responses"), async (_, _) =>
            {
                entered.Writer.TryWrite(true);
                await release.Task;
                return "{}";
            });
            var jobs = new List<EngineeringWorkflowJob>();
            try
            {
                for (int index = 0; index < EngineeringWorkflowJobExecutor.MaxConcurrentJobs; index++)
                    jobs.Add(executor.Start("capacity", "project-capacity"));
                for (int index = 0; index < EngineeringWorkflowJobExecutor.MaxConcurrentJobs; index++)
                {
                    Assert.True(await entered.Reader.WaitToReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
                    Assert.True(entered.Reader.TryRead(out _));
                }

                EngineeringWorkflowJobExecutionException exception = Assert.Throws<EngineeringWorkflowJobExecutionException>(
                    () => jobs.Add(executor.Start("capacity", "project-capacity")));
                Assert.Equal("E_JOB_EXECUTOR_CAPACITY", exception.Code);
            }
            finally
            {
                release.TrySetResult();
                // Succeeded is persisted only after the operation task has fully completed.
                // Drain every delegate before DisposeAsync releases the executor's file lease.
                await Task.WhenAll(jobs.Select(job => WaitForSnapshotAsync(executor, job.JobId)));
            }
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private static async Task<EngineeringWorkflowJobExecutionSnapshot> WaitForSnapshotAsync(
        EngineeringWorkflowJobExecutor executor,
        string jobId,
        Func<EngineeringWorkflowJobState, bool>? predicate = null)
    {
        predicate ??= state => state == EngineeringWorkflowJobState.Succeeded;
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            EngineeringWorkflowJobExecutionSnapshot? snapshot = executor.Get(jobId);
            if (snapshot is not null && predicate(snapshot.Job.State))
                return snapshot;
            await Task.Delay(10);
        }
        throw new TimeoutException($"Job '{jobId}' did not reach the expected state in time.");
    }

    private static string CreateTempRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_workflow_executor_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteTempRoot(string root)
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
