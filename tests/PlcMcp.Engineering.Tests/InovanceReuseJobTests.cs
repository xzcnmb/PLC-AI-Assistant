using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PlcMcp.Engineering.Inovance;

namespace PlcMcp.Engineering.Tests;

/// <summary>
/// Contract tests for the durable reuse job layer (<see cref="ReuseJobService"/> /
/// <see cref="ReuseJobStore"/>). Everything is offline and deterministic: the only backend is a fake
/// <see cref="IReuseBackend"/>, no IDE, vendor DLL, Python, PLC or network is touched, and every wait is
/// bounded (a polling helper or a <see cref="TaskCompletionSource"/> gate, never a fixed long sleep).
/// Covered: backend/operation whitelists, argument cloning, durable queued request before dispatch,
/// per-backend serialization, cross-backend independence, doctor routing, unknown outcomes, backend
/// faults, cancel while queued, cancel while running (late success ignored), path-like job ids,
/// get/list, restart without replay, corrupt/inconsistent records, foreign files and disposal.
/// </summary>
public sealed class InovanceReuseJobTests : IAsyncLifetime
{
    private const int WaitTimeoutMs = 5000;

    private readonly string _root;
    private readonly string _stateRoot;
    private readonly string _workspaceRoot;
    private readonly List<ReuseJobService> _services = new();

    public InovanceReuseJobTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "inovance_reuse_jobs_" + Guid.NewGuid().ToString("N"));
        _stateRoot = Path.Combine(_root, "state");
        _workspaceRoot = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(_workspaceRoot);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var service in _services)
        {
            try
            {
                await service.DisposeAsync();
            }
            catch
            {
                // Best effort: a test failure must not be masked by teardown.
            }
        }

        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }
        catch
        {
            // Best effort.
        }
    }

    // ------------------------------------------------------------------ helpers

    private ReuseConfiguration Configuration(string? stateRoot = null) => new()
    {
        WorkspaceRoot = _workspaceRoot,
        StateRoot = stateRoot ?? _stateRoot,
    };

    private ReuseJobService NewService(params IReuseBackend[] backends)
    {
        var service = new ReuseJobService(Configuration(), backends);
        _services.Add(service);
        return service;
    }

    private static JsonElement Args<T>(T value) => JsonSerializer.SerializeToElement(value);

    private static JsonElement EmptyArgs() => JsonSerializer.SerializeToElement(new Dictionary<string, string>());

    private static ReuseResult Success(string code = "ok", JsonElement? data = null) => new(true, code, "ok", data);

    private static async Task<ReuseJobInfo> WaitForTerminalAsync(
        ReuseJobService service, string jobId, int timeoutMs = WaitTimeoutMs)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMs)
        {
            var info = await service.GetAsync(jobId);
            if (info is not null && !ReuseJobStates.IsUnfinished(info.State))
                return info;
            await Task.Delay(5);
        }

        var last = await service.GetAsync(jobId);
        throw new TimeoutException(
            $"Job '{jobId}' did not reach a terminal state within {timeoutMs} ms (state: {last?.State ?? "missing"}).");
    }

    private static async Task WithTimeoutAsync(Task task, int timeoutMs, string description)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeoutMs));
        if (!ReferenceEquals(completed, task))
            throw new TimeoutException($"Timed out after {timeoutMs} ms: {description}");
        await task;
    }

    private static async Task<T> WithTimeoutAsync<T>(Task<T> task, int timeoutMs, string description)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeoutMs));
        if (!ReferenceEquals(completed, task))
            throw new TimeoutException($"Timed out after {timeoutMs} ms: {description}");
        return await task;
    }

    /// <summary>Builds a syntactically valid schema-1 record so a test can persist a hostile variant.</summary>
    private static string RecordJson(
        string jobId,
        string state,
        string? completedAt = null,
        string? resultJson = null,
        string? startedAt = null,
        int schemaVersion = 1)
    {
        var builder = new StringBuilder();
        builder.Append("{\"schemaVersion\":").Append(schemaVersion);
        builder.Append(",\"jobId\":\"").Append(jobId).Append('"');
        builder.Append(",\"backend\":\"autoshop-h3u\"");
        builder.Append(",\"operation\":\"project_inspect\"");
        builder.Append(",\"state\":\"").Append(state).Append('"');
        builder.Append(",\"createdAt\":\"2026-01-01T00:00:00.0000000+00:00\"");
        if (startedAt is not null)
            builder.Append(",\"startedAt\":\"").Append(startedAt).Append('"');
        if (completedAt is not null)
            builder.Append(",\"completedAt\":\"").Append(completedAt).Append('"');
        builder.Append(",\"arguments\":{\"project\":\"proj\"}");
        if (resultJson is not null)
            builder.Append(",\"result\":").Append(resultJson);
        builder.Append('}');
        return builder.ToString();
    }

    private const string OkResult =
        "{\"success\":true,\"code\":\"ok\",\"message\":\"ok\",\"outcomeUnknown\":false,\"nativeCompiled\":false,\"data\":null}";

    private const string FailedResult =
        "{\"success\":false,\"code\":\"failed\",\"message\":\"no\",\"outcomeUnknown\":false,\"nativeCompiled\":false,\"data\":null}";

    private sealed class FakeBackend : IReuseBackend
    {
        private readonly Func<string, JsonElement, CancellationToken, Task<ReuseResult>> _execute;
        private readonly Func<CancellationToken, Task<ReuseResult>> _doctor;
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _operations = new();
        private int _executeCalls;
        private int _doctorCalls;
        private int _concurrent;
        private int _maxConcurrent;

        public FakeBackend(
            string id,
            Func<string, JsonElement, CancellationToken, Task<ReuseResult>>? execute = null,
            Func<CancellationToken, Task<ReuseResult>>? doctor = null)
        {
            Id = id;
            _execute = execute ?? ((operation, arguments, token) => Task.FromResult(Success()));
            _doctor = doctor ?? (token => Task.FromResult(Success("doctor")));
        }

        public string Id { get; }

        public Task Entered => _entered.Task;

        public Task Finished => _finished.Task;

        public int ExecuteCalls => Volatile.Read(ref _executeCalls);

        public int DoctorCalls => Volatile.Read(ref _doctorCalls);

        public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);

        public IReadOnlyList<string> ExecutedOperations
        {
            get
            {
                lock (_operations)
                    return _operations.ToArray();
            }
        }

        public async Task<ReuseResult> DoctorAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _doctorCalls);
            _entered.TrySetResult();
            try
            {
                return await _doctor(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _finished.TrySetResult();
            }
        }

        public async Task<ReuseResult> ExecuteAsync(
            string operation, JsonElement arguments, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _executeCalls);
            lock (_operations)
                _operations.Add(operation);

            var concurrent = Interlocked.Increment(ref _concurrent);
            UpdateMaxConcurrent(concurrent);
            _entered.TrySetResult();
            try
            {
                return await _execute(operation, arguments, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _concurrent);
                _finished.TrySetResult();
            }
        }

        private void UpdateMaxConcurrent(int observed)
        {
            while (true)
            {
                var current = Volatile.Read(ref _maxConcurrent);
                if (observed <= current)
                    return;
                if (Interlocked.CompareExchange(ref _maxConcurrent, observed, current) == current)
                    return;
            }
        }
    }

    // ------------------------------------------------------------------ submission validation

    [Fact]
    public async Task Submit_RejectsAnUnregisteredBackend_WithoutPersistingAnything()
    {
        var service = NewService(new FakeBackend("autoshop-h3u"));

        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => service.SubmitAsync("inoproshop", "inspect", EmptyArgs()));
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => service.SubmitAsync(" ", "project_inspect", EmptyArgs()));

        Assert.Empty(await service.ListAsync());
        Assert.Empty(Directory.GetFiles(Path.Combine(_stateRoot, "jobs")));
    }

    [Theory]
    [InlineData("autoshop-h3u", "delete_everything")]
    [InlineData("autoshop-h3u", "project_inspect ")]
    [InlineData("autoshop-h3u", "Project_Inspect")]
    [InlineData("autoshop-h3u", "inspect")]
    [InlineData("inoproshop", "run")]
    [InlineData("inoproshop", "compile_all")]
    [InlineData("inoproshop", "../escape")]
    public async Task Submit_RejectsOperationsOutsideTheFrozenWhitelist(string backend, string operation)
    {
        var service = NewService(new FakeBackend("autoshop-h3u"), new FakeBackend("inoproshop"));

        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => service.SubmitAsync(backend, operation, EmptyArgs()));

        Assert.Empty(await service.ListAsync());
        Assert.Empty(Directory.GetFiles(Path.Combine(_stateRoot, "jobs")));
    }

    [Fact]
    public async Task Submit_RejectsArgumentsThatAreNotJsonObjects()
    {
        var service = NewService(new FakeBackend("autoshop-h3u"));

        await Assert.ThrowsAnyAsync<ArgumentException>(() => service.SubmitAsync(
            "autoshop-h3u", "project_inspect", JsonSerializer.SerializeToElement(new[] { 1, 2 })));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => service.SubmitAsync(
            "autoshop-h3u", "project_inspect", JsonSerializer.SerializeToElement("text")));

        Assert.Empty(await service.ListAsync());
    }

    [Fact]
    public void Constructor_RejectsDuplicateOrEmptyBackendIds()
    {
        Assert.Throws<ArgumentException>(() => new ReuseJobService(
            Configuration(),
            new IReuseBackend[] { new FakeBackend("autoshop-h3u"), new FakeBackend("autoshop-h3u") }));
        Assert.Throws<ArgumentException>(() => new ReuseJobService(
            Configuration(),
            new IReuseBackend[] { new FakeBackend(" ") }));
    }

    [Fact]
    public async Task FutureBackend_OnlyRequiresASafeOperationToken()
    {
        var custom = new FakeBackend("custom-vendor");
        var service = NewService(custom);

        var accepted = await service.SubmitAsync("custom-vendor", "inspect_v2", EmptyArgs());
        Assert.Equal(ReuseJobStates.Succeeded, (await WaitForTerminalAsync(service, accepted.JobId)).State);

        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => service.SubmitAsync("custom-vendor", "../escape", EmptyArgs()));
        await Assert.ThrowsAnyAsync<ArgumentException>(
            () => service.SubmitAsync("custom-vendor", "Bad Op", EmptyArgs()));
    }

    // ------------------------------------------------------------------ dispatch contract

    [Fact]
    public async Task DoctorOperation_IsRoutedToDoctorAsync_AndNeverToExecuteAsync()
    {
        var autoShop = new FakeBackend("autoshop-h3u");
        var inoProShop = new FakeBackend("inoproshop");
        var service = NewService(autoShop, inoProShop);

        var first = await service.SubmitAsync("autoshop-h3u", "doctor", EmptyArgs());
        var second = await service.SubmitAsync("inoproshop", "doctor", EmptyArgs());

        Assert.Equal(ReuseJobStates.Succeeded, (await WaitForTerminalAsync(service, first.JobId)).State);
        Assert.Equal(ReuseJobStates.Succeeded, (await WaitForTerminalAsync(service, second.JobId)).State);

        Assert.Equal(1, autoShop.DoctorCalls);
        Assert.Equal(1, inoProShop.DoctorCalls);
        Assert.Equal(0, autoShop.ExecuteCalls + inoProShop.ExecuteCalls);
    }

    [Fact]
    public async Task Submit_PersistsTheQueuedRequestBeforeDispatch_AndReturnsImmediately()
    {
        var observed = new TaskCompletionSource<(string State, JsonElement Arguments)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var backend = new FakeBackend("autoshop-h3u", async (operation, arguments, token) =>
        {
            var records = new ReuseJobStore(_stateRoot).LoadAll();
            if (records.Count == 1)
                observed.TrySetResult((records[0].State, records[0].Arguments));
            await release.Task.ConfigureAwait(false);
            return Success();
        });

        var service = NewService(backend);
        var submitted = await WithTimeoutAsync(
            service.SubmitAsync("autoshop-h3u", "project_inspect", Args(new { project = "proj" })),
            WaitTimeoutMs,
            "SubmitAsync must not wait for the backend");

        Assert.Equal(ReuseJobStates.Queued, submitted.State);
        Assert.Equal("autoshop-h3u", submitted.Backend);
        Assert.Equal("project_inspect", submitted.Operation);

        var persisted = await WithTimeoutAsync(
            observed.Task, WaitTimeoutMs, "the backend to observe the persisted request");
        Assert.Equal(ReuseJobStates.Running, persisted.State);
        Assert.Equal("proj", persisted.Arguments.GetProperty("project").GetString());

        release.SetResult();
        Assert.Equal(ReuseJobStates.Succeeded, (await WaitForTerminalAsync(service, submitted.JobId)).State);
    }

    [Fact]
    public async Task Submit_ClonesArguments_SoTheCallerDocumentMayBeDisposed()
    {
        JsonElement captured = default;
        var backend = new FakeBackend("autoshop-h3u", (operation, arguments, token) =>
        {
            captured = arguments;
            return Task.FromResult(Success());
        });
        var service = NewService(backend);

        string jobId;
        using (var document = JsonDocument.Parse("{\"project\":\"proj-a\"}"))
        {
            jobId = (await service.SubmitAsync("autoshop-h3u", "project_inspect", document.RootElement)).JobId;
        }

        var done = await WaitForTerminalAsync(service, jobId);
        Assert.Equal(ReuseJobStates.Succeeded, done.State);
        Assert.Equal("proj-a", captured.GetProperty("project").GetString());

        var persisted = new ReuseJobStore(_stateRoot).Load(jobId);
        Assert.NotNull(persisted);
        Assert.Equal("proj-a", persisted!.Arguments.GetProperty("project").GetString());
    }

    [Fact]
    public async Task SameBackend_RunsOneJobAtATime()
    {
        var backend = new FakeBackend("autoshop-h3u", async (operation, arguments, token) =>
        {
            // Two yields give a second job every chance to overlap if serialization were broken.
            await Task.Yield();
            await Task.Yield();
            return Success();
        });
        var service = NewService(backend);

        var operations = new[] { "project_inspect", "project_audit", "project_search", "capabilities" };
        var jobIds = new List<string>();
        foreach (var operation in operations)
            jobIds.Add((await service.SubmitAsync("autoshop-h3u", operation, EmptyArgs())).JobId);

        foreach (var jobId in jobIds)
            Assert.Equal(ReuseJobStates.Succeeded, (await WaitForTerminalAsync(service, jobId)).State);

        Assert.Equal(1, backend.MaxConcurrent);
        Assert.Equal(operations.Length, backend.ExecuteCalls);
        Assert.Equal(
            operations.OrderBy(name => name, StringComparer.Ordinal).ToArray(),
            backend.ExecutedOperations.OrderBy(name => name, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task DifferentBackends_RunIndependently()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = new FakeBackend("autoshop-h3u", async (operation, arguments, token) =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return Success();
        });
        var independent = new FakeBackend("inoproshop");
        var service = NewService(blocking, independent);

        var blocked = await service.SubmitAsync("autoshop-h3u", "project_inspect", EmptyArgs());
        await WithTimeoutAsync(entered.Task, WaitTimeoutMs, "the AutoShop job to block the backend");

        var free = await service.SubmitAsync("inoproshop", "inspect", EmptyArgs());
        Assert.Equal(ReuseJobStates.Succeeded, (await WaitForTerminalAsync(service, free.JobId)).State);

        var blockedNow = await service.GetAsync(blocked.JobId);
        Assert.Equal(ReuseJobStates.Running, blockedNow!.State);

        release.SetResult();
        Assert.Equal(ReuseJobStates.Succeeded, (await WaitForTerminalAsync(service, blocked.JobId)).State);
    }

    // ------------------------------------------------------------------ results and failures

    [Fact]
    public async Task OutcomeUnknownResult_IsPersistedAsUnknown_AndNeverClaimsSuccess()
    {
        var backend = new FakeBackend("autoshop-h3u", (operation, arguments, token) => Task.FromResult(
            new ReuseResult(true, "timeout", "wrapper exceeded its timeout", null, OutcomeUnknown: true)));
        var service = NewService(backend);

        var info = await service.SubmitAsync("autoshop-h3u", "project_build_copy", EmptyArgs());
        var done = await WaitForTerminalAsync(service, info.JobId);

        Assert.Equal(ReuseJobStates.Unknown, done.State);
        Assert.NotNull(done.Result);
        Assert.True(done.Result!.OutcomeUnknown);
        Assert.False(done.Result.Success);

        var persisted = new ReuseJobStore(_stateRoot).Load(info.JobId);
        Assert.NotNull(persisted);
        Assert.Equal(ReuseJobStates.Unknown, persisted!.State);
        Assert.True(persisted.Result!.OutcomeUnknown);
        Assert.False(persisted.Result.Success);
    }

    [Fact]
    public async Task BackendException_IsUnknownForExecute_AndFailedForDoctor()
    {
        var executeFailure = new FakeBackend(
            "autoshop-h3u", (operation, arguments, token) => throw new InvalidOperationException("wrapper crashed"));
        var doctorFailure = new FakeBackend(
            "inoproshop", doctor: token => throw new IOException("profile unreadable"));
        var service = NewService(executeFailure, doctorFailure);

        var executed = await service.SubmitAsync("autoshop-h3u", "project_inspect", EmptyArgs());
        var doctored = await service.SubmitAsync("inoproshop", "doctor", EmptyArgs());

        var executeDone = await WaitForTerminalAsync(service, executed.JobId);
        Assert.Equal(ReuseJobStates.Unknown, executeDone.State);
        Assert.False(executeDone.Result!.Success);
        Assert.True(executeDone.Result.OutcomeUnknown);
        Assert.Equal("backend_exception", executeDone.Result.Code);

        var doctorDone = await WaitForTerminalAsync(service, doctored.JobId);
        Assert.Equal(ReuseJobStates.Failed, doctorDone.State);
        Assert.False(doctorDone.Result!.Success);
        Assert.False(doctorDone.Result.OutcomeUnknown);
        Assert.Equal("backend_exception", doctorDone.Result.Code);
    }

    // ------------------------------------------------------------------ cancellation

    [Fact]
    public async Task CancelQueuedJob_IsCancelled_WithoutBeingDispatched()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeBackend("autoshop-h3u", async (operation, arguments, token) =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return Success();
        });
        var service = NewService(backend);

        var running = await service.SubmitAsync("autoshop-h3u", "project_inspect", EmptyArgs());
        await WithTimeoutAsync(entered.Task, WaitTimeoutMs, "the first job to occupy the backend");

        var queued = await service.SubmitAsync("autoshop-h3u", "project_audit", EmptyArgs());
        Assert.Equal(ReuseJobStates.Queued, (await service.GetAsync(queued.JobId))!.State);

        var cancelled = await service.CancelAsync(queued.JobId);
        Assert.NotNull(cancelled);
        Assert.Equal(ReuseJobStates.Cancelled, cancelled!.State);
        Assert.False(cancelled.Result!.Success);
        Assert.Equal("cancelled", cancelled.Result.Code);
        Assert.NotNull(cancelled.CompletedAt);

        Assert.Equal(1, backend.ExecuteCalls);
        Assert.Equal(new[] { "project_inspect" }, backend.ExecutedOperations);

        var persisted = new ReuseJobStore(_stateRoot).Load(queued.JobId);
        Assert.Equal(ReuseJobStates.Cancelled, persisted!.State);

        release.SetResult();
        Assert.Equal(ReuseJobStates.Succeeded, (await WaitForTerminalAsync(service, running.JobId)).State);
        Assert.Equal(ReuseJobStates.Cancelled, (await service.GetAsync(queued.JobId))!.State);
    }

    [Fact]
    public async Task CancelRunningJob_BecomesUnknown_AndALateSuccessIsIgnored()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeBackend("autoshop-h3u", async (operation, arguments, token) =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
            return Success();
        });
        var service = NewService(backend);

        var info = await service.SubmitAsync("autoshop-h3u", "native_compile_copy", EmptyArgs());
        await WithTimeoutAsync(entered.Task, WaitTimeoutMs, "the job to start");

        var cancelled = await service.CancelAsync(info.JobId);
        Assert.NotNull(cancelled);
        Assert.Equal(ReuseJobStates.Unknown, cancelled!.State);
        Assert.False(cancelled.Result!.Success);
        Assert.True(cancelled.Result.OutcomeUnknown);
        Assert.Equal("cancelled", cancelled.Result.Code);

        // The backend still completes successfully afterwards; the terminal state must not become success.
        release.SetResult();
        await WithTimeoutAsync(backend.Finished, WaitTimeoutMs, "the backend call to finish");
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var current = await service.GetAsync(info.JobId);
            Assert.Equal(ReuseJobStates.Unknown, current!.State);
            Assert.False(current.Result!.Success);
            await Task.Delay(5);
        }

        var persisted = new ReuseJobStore(_stateRoot).Load(info.JobId);
        Assert.Equal(ReuseJobStates.Unknown, persisted!.State);
        Assert.False(persisted.Result!.Success);
        Assert.True(persisted.Result.OutcomeUnknown);
    }

    [Fact]
    public async Task Cancel_IsIdempotentForTerminalJobs_AndNullForUnknownIds()
    {
        var service = NewService(new FakeBackend("autoshop-h3u"));
        var info = await service.SubmitAsync("autoshop-h3u", "project_inspect", EmptyArgs());
        Assert.Equal(ReuseJobStates.Succeeded, (await WaitForTerminalAsync(service, info.JobId)).State);

        var again = await service.CancelAsync(info.JobId);
        Assert.NotNull(again);
        Assert.Equal(ReuseJobStates.Succeeded, again!.State);
        Assert.True(again.Result!.Success);

        Assert.Null(await service.CancelAsync(Guid.NewGuid().ToString("N")));
        Assert.Null(await service.GetAsync(Guid.NewGuid().ToString("N")));
    }

    // ------------------------------------------------------------------ job id and state access

    [Theory]
    [InlineData("../escape")]
    [InlineData("..\\escape")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("sub/dir")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("CON")]
    [InlineData("job.json")]
    [InlineData("has space")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetAndCancel_RejectPathLikeJobIds(string jobId)
    {
        var service = NewService(new FakeBackend("autoshop-h3u"));

        await Assert.ThrowsAnyAsync<ArgumentException>(() => service.GetAsync(jobId));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => service.CancelAsync(jobId));
        Assert.False(ReuseJobStore.IsValidJobId(jobId));
    }

    [Fact]
    public async Task GetAndCancel_RejectOverlongJobIds()
    {
        var service = NewService(new FakeBackend("autoshop-h3u"));
        var tooLong = new string('a', 65);

        Assert.False(ReuseJobStore.IsValidJobId(tooLong));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => service.GetAsync(tooLong));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => service.CancelAsync(tooLong));
    }

    [Fact]
    public async Task List_ReturnsEveryJob_OldestFirst()
    {
        var service = NewService(new FakeBackend("autoshop-h3u"), new FakeBackend("inoproshop"));

        var first = await service.SubmitAsync("autoshop-h3u", "capabilities", EmptyArgs());
        var second = await service.SubmitAsync("inoproshop", "inspect", EmptyArgs());
        var third = await service.SubmitAsync("autoshop-h3u", "project_inspect", EmptyArgs());

        foreach (var job in new[] { first, second, third })
            Assert.Equal(ReuseJobStates.Succeeded, (await WaitForTerminalAsync(service, job.JobId)).State);

        var jobs = await service.ListAsync();
        Assert.Equal(3, jobs.Count);
        Assert.Equal(
            new[] { first.JobId, second.JobId, third.JobId }.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            jobs.Select(job => job.JobId).OrderBy(id => id, StringComparer.Ordinal).ToArray());

        for (var index = 1; index < jobs.Count; index++)
            Assert.True(jobs[index - 1].CreatedAt <= jobs[index].CreatedAt);

        Assert.All(jobs, job => Assert.Equal(ReuseJobStates.Succeeded, job.State));
        Assert.All(jobs, job => Assert.NotNull(job.CompletedAt));
        Assert.All(jobs, job => Assert.NotNull(job.Result));
    }

    // ------------------------------------------------------------------ persistence and recovery

    [Fact]
    public async Task Restart_MarksInterruptedJobsUnknown_AndNeverReplaysThem()
    {
        var store = new ReuseJobStore(_stateRoot);
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-10);

        var queuedId = Guid.NewGuid().ToString("N");
        store.Save(new ReuseJobRecord(
            queuedId, "autoshop-h3u", "project_inspect", ReuseJobStates.Queued, createdAt, Args(new { project = "proj" })));

        var runningId = Guid.NewGuid().ToString("N");
        store.Save(new ReuseJobRecord(
            runningId, "inoproshop", "compile", ReuseJobStates.Running, createdAt, Args(new { project = "proj" }))
        {
            StartedAt = createdAt.AddSeconds(1),
        });

        var autoShop = new FakeBackend("autoshop-h3u");
        var inoProShop = new FakeBackend("inoproshop");
        var service = NewService(autoShop, inoProShop);

        foreach (var jobId in new[] { queuedId, runningId })
        {
            var info = await service.GetAsync(jobId);
            Assert.NotNull(info);
            Assert.Equal(ReuseJobStates.Unknown, info!.State);
            Assert.NotNull(info.CompletedAt);
            Assert.False(info.Result!.Success);
            Assert.True(info.Result.OutcomeUnknown);

            // The recovery is durable, so a second restart cannot turn it back into a replayable request.
            var persisted = new ReuseJobStore(_stateRoot).Load(jobId);
            Assert.NotNull(persisted);
            Assert.Equal(ReuseJobStates.Unknown, persisted!.State);
            Assert.True(persisted.Result!.OutcomeUnknown);
        }

        Assert.Equal(0, autoShop.ExecuteCalls + autoShop.DoctorCalls);
        Assert.Equal(0, inoProShop.ExecuteCalls + inoProShop.DoctorCalls);

        var fresh = await service.SubmitAsync("autoshop-h3u", "project_inspect", EmptyArgs());
        Assert.Equal(ReuseJobStates.Succeeded, (await WaitForTerminalAsync(service, fresh.JobId)).State);
    }

    [Fact]
    public void Constructor_FailsClosed_OnCorruptOrInconsistentRecords()
    {
        var jobId = Guid.NewGuid().ToString("N");
        const string timestamp = "2026-01-01T00:00:01.0000000+00:00";

        var cases = new (string Name, string Payload)[]
        {
            ("invalid json", "{ not json"),
            ("not an object", "[]"),
            ("unsupported schema", "{\"schemaVersion\":99,\"jobId\":\"" + jobId + "\"}"),
            ("unknown state", RecordJson(jobId, "paused")),
            ("mismatched job id", RecordJson(Guid.NewGuid().ToString("N"), ReuseJobStates.Queued)),
            ("succeeded without a certain success",
                RecordJson(jobId, ReuseJobStates.Succeeded, completedAt: timestamp, resultJson: FailedResult)),
            ("unknown without an unknown outcome",
                RecordJson(jobId, ReuseJobStates.Unknown, completedAt: timestamp, resultJson: OkResult)),
            ("queued with a result",
                RecordJson(jobId, ReuseJobStates.Queued, resultJson: OkResult)),
            ("terminal without completedAt",
                RecordJson(jobId, ReuseJobStates.Failed, resultJson: FailedResult)),
            ("running without startedAt",
                RecordJson(jobId, ReuseJobStates.Running)),
        };

        foreach (var (name, payload) in cases)
        {
            var stateRoot = Path.Combine(_root, "corrupt_" + Guid.NewGuid().ToString("N"));
            var store = new ReuseJobStore(stateRoot);
            File.WriteAllText(store.GetRecordPath(jobId), payload);
            var exception = Record.Exception(
                () => new ReuseJobService(
                    Configuration(stateRoot), new IReuseBackend[] { new FakeBackend("autoshop-h3u") }));

            Assert.True(
                exception is ReuseJobStoreException,
                $"case '{name}' must fail closed with ReuseJobStoreException, but got {exception?.GetType().Name ?? "no exception"}");
            Assert.True(
                exception!.Message.Contains("record", StringComparison.OrdinalIgnoreCase),
                $"case '{name}' must explain which record is unusable: {exception.Message}");
        }
    }

    [Fact]
    public async Task ForeignFilesInTheJobsDirectory_AreIgnored()
    {
        var store = new ReuseJobStore(_stateRoot);
        File.WriteAllText(Path.Combine(store.JobsDirectory, "notes.txt"), "operator notes");
        File.WriteAllText(Path.Combine(store.JobsDirectory, "readme.md"), "not a job");
        File.WriteAllText(Path.Combine(store.JobsDirectory, "leftover.tmp"), "partial write");

        var service = NewService(new FakeBackend("autoshop-h3u"));
        Assert.Empty(await service.ListAsync());

        var info = await service.SubmitAsync("autoshop-h3u", "project_inspect", EmptyArgs());
        Assert.Equal(ReuseJobStates.Succeeded, (await WaitForTerminalAsync(service, info.JobId)).State);
        Assert.Single(await service.ListAsync());
    }

    [Fact]
    public void StateRoot_MustBeExplicitAbsolute_AndFreeOfTraversal()
    {
        Assert.Throws<ArgumentException>(() => new ReuseJobStore("state"));
        Assert.Throws<ArgumentException>(() => new ReuseJobStore(string.Empty));
        Assert.Throws<ArgumentException>(() => new ReuseJobStore("   "));
        Assert.Throws<ArgumentException>(() => new ReuseJobStore(Path.Combine(_root, "..", "outside")));

        var existingFile = Path.Combine(_root, "state-file.txt");
        File.WriteAllText(existingFile, "not a directory");
        Assert.Throws<ArgumentException>(() => new ReuseJobStore(existingFile));

        Assert.Throws<ArgumentException>(() => new ReuseJobService(
            Configuration("relative-state"), new IReuseBackend[] { new FakeBackend("autoshop-h3u") }));

        var store = new ReuseJobStore(Path.Combine(_root, "fresh-state"));
        Assert.True(Directory.Exists(store.JobsDirectory));
        Assert.Equal(Path.Combine(store.StateRoot, "jobs"), store.JobsDirectory);
        Assert.True(Path.IsPathFullyQualified(store.StateRoot));
    }

    [Fact]
    public async Task Records_AreReplacedAtomically_AndLeaveNoTemporaryFiles()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeBackend("autoshop-h3u", async (operation, arguments, token) =>
        {
            await release.Task.ConfigureAwait(false);
            return Success();
        });
        var service = NewService(backend);
        var store = new ReuseJobStore(_stateRoot);

        var info = await service.SubmitAsync("autoshop-h3u", "project_inspect", Args(new { project = "proj" }));
        var path = store.GetRecordPath(info.JobId);
        release.SetResult();

        var parsed = 0;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
                Assert.Equal(info.JobId, document.RootElement.GetProperty("jobId").GetString());
                parsed++;
            }
            catch (IOException)
            {
                // A concurrent atomic replace can briefly deny sharing; a torn record is what matters.
            }

            await Task.Yield();
        }

        Assert.True(parsed > 0, "at least one read must observe a complete record");
        Assert.Equal(ReuseJobStates.Succeeded, (await WaitForTerminalAsync(service, info.JobId)).State);
        Assert.Empty(Directory.GetFiles(store.JobsDirectory, "*.tmp"));

        using var final = JsonDocument.Parse(File.ReadAllBytes(path));
        Assert.Equal(ReuseJobStates.Succeeded, final.RootElement.GetProperty("state").GetString());
    }

    // ------------------------------------------------------------------ disposal

    [Fact]
    public async Task Dispose_RejectsNewSubmits_AndPersistsAnHonestUnknownState()
    {
        var backend = new FakeBackend("autoshop-h3u", async (operation, arguments, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return Success();
        });
        var service = new ReuseJobService(Configuration(), new IReuseBackend[] { backend });

        var info = await service.SubmitAsync("autoshop-h3u", "native_compile_copy", EmptyArgs());
        await WithTimeoutAsync(backend.Entered, WaitTimeoutMs, "the job to start");

        await service.DisposeAsync();

        await Assert.ThrowsAnyAsync<ObjectDisposedException>(
            () => service.SubmitAsync("autoshop-h3u", "project_inspect", EmptyArgs()));
        await Assert.ThrowsAnyAsync<ObjectDisposedException>(() => service.CancelAsync(info.JobId));

        var persisted = new ReuseJobStore(_stateRoot).Load(info.JobId);
        Assert.NotNull(persisted);
        Assert.Equal(ReuseJobStates.Unknown, persisted!.State);
        Assert.False(persisted.Result!.Success);
        Assert.True(persisted.Result.OutcomeUnknown);

        // Reads stay available after disposal (no side effect, useful while shutting down).
        var snapshot = await service.GetAsync(info.JobId);
        Assert.NotNull(snapshot);
        Assert.Equal(ReuseJobStates.Unknown, snapshot!.State);
    }
}
