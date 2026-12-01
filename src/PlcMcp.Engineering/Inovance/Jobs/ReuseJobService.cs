using System.Text.Json;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Durable offline reuse job queue. One backend may run only one job at a time (per-backend
/// serialization); different backends run independently and never block each other.
/// <para>
/// Contract highlights (docs/inovance-reuse-contracts.md §共享类型):
/// <list type="bullet">
/// <item><see cref="SubmitAsync"/> validates the backend and operation against the frozen whitelists,
/// clones the arguments, persists a <c>queued</c> record and returns the job id immediately. It never
/// waits for an IDE, a vendor process or a build.</item>
/// <item>Operation <c>doctor</c> is routed to <see cref="IReuseBackend.DoctorAsync"/>; every other
/// operation goes to <see cref="IReuseBackend.ExecuteAsync"/>.</item>
/// <item>Nothing is ever retried. A result whose <see cref="ReuseResult.OutcomeUnknown"/> is set is
/// persisted as <c>unknown</c>, and success is never claimed for it.</item>
/// <item>On construction, records left <c>queued</c>/<c>running</c> by a previous process are marked
/// <c>unknown</c> and are <b>not</b> replayed.</item>
/// <item>Cancelling a queued job yields <c>cancelled</c> (nothing ran). Cancelling a running job yields
/// <c>unknown</c>: the backend may already have produced side effects, so no success is reported and a
/// late success result is ignored.</item>
/// </list>
/// </para>
/// </summary>
public sealed class ReuseJobService : IAsyncDisposable
{
    /// <summary>Upper bound on how long <see cref="DisposeAsync"/> waits for in-flight jobs.</summary>
    private static readonly TimeSpan DisposeGrace = TimeSpan.FromSeconds(5);

    private readonly ReuseJobStore _store;
    private readonly Dictionary<string, IReuseBackend> _backends = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ReuseJobRecord> _records = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JobRuntime> _runtime = new(StringComparer.Ordinal);
    private readonly object _sync = new();
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;

    public ReuseJobService(ReuseConfiguration configuration, IEnumerable<IReuseBackend> backends)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(backends);

        _store = new ReuseJobStore(configuration.StateRoot);

        foreach (var backend in backends)
        {
            if (backend is null)
                throw new ArgumentException("The backend collection must not contain null entries.", nameof(backends));
            var id = backend.Id;
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Every reuse backend must expose a non-empty Id.", nameof(backends));
            if (!_backends.TryAdd(id, backend))
                throw new ArgumentException($"Duplicate reuse backend id '{id}'.", nameof(backends));
            _gates[id] = new SemaphoreSlim(1, 1);
        }

        RecoverPersistedJobs();
    }

    /// <summary>Canonical absolute state root used for the durable job records.</summary>
    public string StateRoot => _store.StateRoot;

    /// <summary>
    /// Persists a queued request and returns immediately with the job id. Throws
    /// <see cref="ArgumentException"/> for an unregistered backend, an operation outside the frozen
    /// whitelist, or arguments that are not a JSON object; <see cref="ObjectDisposedException"/> after
    /// <see cref="DisposeAsync"/>.
    /// </summary>
    public Task<ReuseJobInfo> SubmitAsync(
        string backend,
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var backendId = RequireRegisteredBackend(backend);
        var operationName = ReuseOperationPolicy.RequireOperation(backendId, operation, nameof(operation));
        var clonedArguments = CloneArguments(arguments);
        var jobId = Guid.NewGuid().ToString("N");
        var record = new ReuseJobRecord(
            jobId, backendId, operationName, ReuseJobStates.Queued, DateTimeOffset.UtcNow, clonedArguments);

        ReuseJobInfo snapshot;
        JobRuntime runtime;
        lock (_sync)
        {
            ThrowIfDisposed();

            // Durable before dispatch: a crash right after this call can never lose the request, and the
            // recovered record is reported as unknown instead of being replayed.
            _store.Save(record);

            _records[jobId] = record;
            runtime = new JobRuntime(CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token));
            _runtime[jobId] = runtime;
            runtime.Task = Task.Run(() => RunAsync(record, runtime), CancellationToken.None);
            snapshot = record.ToInfo();
        }

        return Task.FromResult(snapshot);
    }

    /// <summary>
    /// Returns the current snapshot of one job, or <c>null</c> when no such job exists. A job id that is
    /// not a single safe path segment (separators, dots, drive letters, reserved device names) is
    /// rejected with <see cref="ArgumentException"/> instead of being used as a path.
    /// </summary>
    public Task<ReuseJobInfo?> GetAsync(string jobId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = ReuseJobStore.RequireValidJobId(jobId, nameof(jobId));
        lock (_sync)
        {
            return Task.FromResult(_records.TryGetValue(id, out var record) ? record.ToInfo() : null);
        }
    }

    /// <summary>
    /// Requests cancellation. A queued job becomes <c>cancelled</c> without being dispatched; a running
    /// job becomes <c>unknown</c> because the backend may already have produced side effects. A job that
    /// already reached a terminal state is returned unchanged (idempotent). Returns <c>null</c> when the
    /// job id is unknown.
    /// </summary>
    public Task<ReuseJobInfo?> CancelAsync(string jobId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = ReuseJobStore.RequireValidJobId(jobId, nameof(jobId));

        ReuseJobInfo? info;
        JobRuntime? runtime;
        lock (_sync)
        {
            ThrowIfDisposed();
            if (!_records.TryGetValue(id, out var record))
                return Task.FromResult<ReuseJobInfo?>(null);

            if (ReuseJobStates.IsTerminal(record.State))
                return Task.FromResult<ReuseJobInfo?>(record.ToInfo());

            if (string.Equals(record.State, ReuseJobStates.Running, StringComparison.Ordinal))
            {
                record.State = ReuseJobStates.Unknown;
                record.Result = new ReuseResult(
                    false,
                    "cancelled",
                    "Cancellation was requested while the job was running. The operation may have partially executed; its outcome is unknown and it is not retried.",
                    null,
                    OutcomeUnknown: true);
            }
            else
            {
                record.State = ReuseJobStates.Cancelled;
                record.Result = new ReuseResult(
                    false,
                    "cancelled",
                    "Job was cancelled before it started; nothing was executed.");
            }

            record.CompletedAt = DateTimeOffset.UtcNow;
            record.StateReason = "cancel_requested";
            _store.Save(record);
            info = record.ToInfo();
            _runtime.TryGetValue(id, out runtime);
        }

        // Signalling happens outside the lock: cancellation callbacks run synchronously and a backend
        // may need to tear down a process. The terminal state above is already durable, so a callback
        // failure cannot make the job look successful.
        try
        {
            runtime?.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The job finished between the lock and here; its terminal state is already correct.
        }
        catch (AggregateException)
        {
            // A backend callback threw while unwinding; the state above stays authoritative.
        }

        return Task.FromResult(info);
    }

    /// <summary>All known jobs, oldest first. Reads are safe while jobs run and after disposal.</summary>
    public Task<IReadOnlyList<ReuseJobInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            IReadOnlyList<ReuseJobInfo> jobs = _records.Values
                .OrderBy(record => record.CreatedAt)
                .ThenBy(record => record.JobId, StringComparer.Ordinal)
                .Select(record => record.ToInfo())
                .ToArray();
            return Task.FromResult(jobs);
        }
    }

    /// <summary>
    /// Stops accepting new jobs, cancels in-flight ones (their honest terminal state is persisted) and
    /// waits a bounded time for them. The per-backend gates are intentionally not disposed: a job that
    /// overruns the grace period may still be unwinding and must not observe a disposed semaphore.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        JobRuntime[] pending;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            pending = _runtime.Values.ToArray();
        }

        try
        {
            _shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (AggregateException)
        {
            // A backend callback threw while unwinding; every job still persists its own honest state.
        }

        var tasks = pending.Select(item => item.Task).OfType<Task>().ToArray();
        if (tasks.Length > 0)
        {
            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(DisposeGrace)).ConfigureAwait(false);
        }

        lock (_sync)
        {
            foreach (var runtime in pending)
            {
                if (runtime.Task is null || runtime.Task.IsCompleted)
                    runtime.Dispose();
            }
            _runtime.Clear();
        }

        try
        {
            _shutdown.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // ------------------------------------------------------------------ queue mechanics

    private void RecoverPersistedJobs()
    {
        foreach (var record in _store.LoadAll())
        {
            if (ReuseJobStates.IsUnfinished(record.State))
            {
                var interruptedState = record.State;
                record.State = ReuseJobStates.Unknown;
                record.CompletedAt = DateTimeOffset.UtcNow;
                record.StateReason = "interrupted";
                record.Result = new ReuseResult(
                    false,
                    "interrupted",
                    $"The job was still '{interruptedState}' when the service last stopped. It is not replayed; its outcome is unknown and the operation must be re-inspected before any further change.",
                    null,
                    OutcomeUnknown: true);

                // Durable immediately: a second crash cannot turn it back into a replayable request.
                _store.Save(record);
            }

            _records[record.JobId] = record;
        }
    }

    private async Task RunAsync(ReuseJobRecord record, JobRuntime runtime)
    {
        var cancellationToken = runtime.Cancellation.Token;
        var gate = _gates[record.Backend];
        var started = false;

        try
        {
            // Per-backend serialization. A queued job waiting here is not "running" yet.
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!TryBeginRun(record))
                    return; // cancelled while queued: never dispatched

                started = true;
                var result = await InvokeBackendAsync(record, cancellationToken).ConfigureAwait(false);
                CompleteWithResult(record, result);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            if (started)
                MarkCancelledWhileRunning(record, cancellationToken.IsCancellationRequested);
            else
                MarkCancelledWhileQueued(record);
        }
        catch (Exception exception)
        {
            MarkFaulted(record, exception, started);
        }
        finally
        {
            lock (_sync)
            {
                if (_runtime.TryGetValue(record.JobId, out var tracked) && ReferenceEquals(tracked, runtime))
                    _runtime.Remove(record.JobId);
            }
            runtime.Dispose();
        }
    }

    private bool TryBeginRun(ReuseJobRecord record)
    {
        lock (_sync)
        {
            if (!_records.TryGetValue(record.JobId, out var current))
                return false;
            if (!string.Equals(current.State, ReuseJobStates.Queued, StringComparison.Ordinal))
                return false; // cancelled before it started

            current.State = ReuseJobStates.Running;
            current.StartedAt = DateTimeOffset.UtcNow;
            _store.Save(current);
            return true;
        }
    }

    private Task<ReuseResult> InvokeBackendAsync(ReuseJobRecord record, CancellationToken cancellationToken)
    {
        var backend = _backends[record.Backend];
        return ReuseOperationPolicy.IsDoctor(record.Operation)
            ? backend.DoctorAsync(cancellationToken)
            : backend.ExecuteAsync(record.Operation, record.Arguments, cancellationToken);
    }

    private void CompleteWithResult(ReuseJobRecord record, ReuseResult? result)
    {
        lock (_sync)
        {
            if (!_records.TryGetValue(record.JobId, out var current))
                return;
            if (!string.Equals(current.State, ReuseJobStates.Running, StringComparison.Ordinal))
                return; // a cancellation already fixed the terminal state; a late result never overrides it

            var normalized = Normalize(result);
            current.Result = normalized;
            current.CompletedAt = DateTimeOffset.UtcNow;
            current.State = normalized.OutcomeUnknown
                ? ReuseJobStates.Unknown
                : normalized.Success
                    ? ReuseJobStates.Succeeded
                    : ReuseJobStates.Failed;
            TryPersist(current);
        }
    }

    private void MarkCancelledWhileRunning(ReuseJobRecord record, bool cancellationRequested)
    {
        lock (_sync)
        {
            if (!_records.TryGetValue(record.JobId, out var current))
                return;
            if (!string.Equals(current.State, ReuseJobStates.Running, StringComparison.Ordinal))
                return; // CancelAsync already wrote the honest terminal state

            current.State = ReuseJobStates.Unknown;
            current.Result = cancellationRequested
                ? new ReuseResult(
                    false,
                    "cancelled",
                    "Cancellation was requested while the job was running. The operation may have partially executed; its outcome is unknown and it is not retried.",
                    null,
                    OutcomeUnknown: true)
                : new ReuseResult(
                    false,
                    "backend_cancelled",
                    "The backend cancelled the operation after it started without a local cancel request. The operation may have partially executed; its outcome is unknown and it is not retried.",
                    null,
                    OutcomeUnknown: true);
            current.CompletedAt = DateTimeOffset.UtcNow;
            current.StateReason = cancellationRequested ? "cancel_requested" : "backend_cancelled";
            TryPersist(current);
        }
    }

    private void MarkCancelledWhileQueued(ReuseJobRecord record)
    {
        lock (_sync)
        {
            if (!_records.TryGetValue(record.JobId, out var current))
                return;
            if (!string.Equals(current.State, ReuseJobStates.Queued, StringComparison.Ordinal))
                return;

            current.State = ReuseJobStates.Cancelled;
            current.Result = new ReuseResult(
                false,
                "cancelled",
                "Job was cancelled before it started; nothing was executed.");
            current.CompletedAt = DateTimeOffset.UtcNow;
            current.StateReason = "cancel_requested";
            TryPersist(current);
        }
    }

    private void MarkFaulted(ReuseJobRecord record, Exception exception, bool started)
    {
        lock (_sync)
        {
            if (!_records.TryGetValue(record.JobId, out var current))
                return;
            if (ReuseJobStates.IsTerminal(current.State))
                return;

            var detail = exception.GetType().Name + ": " + exception.Message;
            if (!started)
            {
                // Dispatch never happened, so no side effect can exist.
                current.State = ReuseJobStates.Failed;
                current.Result = new ReuseResult(
                    false,
                    "state_store_failure",
                    "The job could not be dispatched because its state could not be persisted: " + detail);
            }
            else if (ReuseOperationPolicy.IsDoctor(current.Operation))
            {
                // Doctor is read-only, so an unexpected fault is a definite failure.
                current.State = ReuseJobStates.Failed;
                current.Result = new ReuseResult(false, "backend_exception", "Doctor failed with " + detail);
            }
            else
            {
                current.State = ReuseJobStates.Unknown;
                current.Result = new ReuseResult(
                    false,
                    "backend_exception",
                    "The backend threw " + detail + " after the operation started. It may have partially executed; its outcome is unknown and it is not retried.",
                    null,
                    OutcomeUnknown: true);
            }

            current.CompletedAt = DateTimeOffset.UtcNow;
            current.StateReason = "backend_fault";
            TryPersist(current);
        }
    }

    /// <summary>
    /// Never trust a backend result: a missing result is unknown, an unknown outcome can never be a
    /// success, and empty code/message are filled so the persisted record stays self-consistent.
    /// </summary>
    private static ReuseResult Normalize(ReuseResult? result)
    {
        if (result is null)
        {
            return new ReuseResult(
                false,
                "backend_result_missing",
                "The backend returned no result. The outcome is unknown and the job is not retried.",
                null,
                OutcomeUnknown: true);
        }

        var outcomeUnknown = result.OutcomeUnknown;
        var success = result.Success && !outcomeUnknown;
        return result with
        {
            Success = success,
            Code = string.IsNullOrWhiteSpace(result.Code) ? (success ? "ok" : "failed") : result.Code,
            Message = result.Message ?? string.Empty,
            OutcomeUnknown = outcomeUnknown,
        };
    }

    /// <summary>
    /// Best-effort persistence for terminal transitions: the in-memory state is already authoritative, so
    /// a disk failure must not turn a finished job into an exception. A record left on disk in
    /// <c>running</c> is recovered as <c>unknown</c> on the next start, which stays honest.
    /// </summary>
    private void TryPersist(ReuseJobRecord record)
    {
        try
        {
            _store.Save(record);
        }
        catch (ReuseJobStoreException)
        {
        }
    }

    private string RequireRegisteredBackend(string? backendId)
    {
        if (string.IsNullOrWhiteSpace(backendId))
            throw new ArgumentException("backend is required.", nameof(backendId));
        if (!_backends.ContainsKey(backendId))
        {
            throw new ArgumentException(
                $"Unknown reuse backend '{backendId}'. Registered backends: {string.Join(", ", _backends.Keys.OrderBy(id => id, StringComparer.Ordinal))}.",
                nameof(backendId));
        }
        return backendId;
    }

    private static JsonElement CloneArguments(JsonElement arguments)
    {
        if (arguments.ValueKind == JsonValueKind.Undefined)
        {
            using var empty = JsonDocument.Parse("{}");
            return empty.RootElement.Clone();
        }

        if (arguments.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("arguments must be a JSON object.", nameof(arguments));

        try
        {
            return arguments.Clone();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            throw new ArgumentException(
                "arguments could not be cloned: the JSON document was disposed or is not readable.",
                nameof(arguments),
                exception);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ReuseJobService));
    }

    private sealed class JobRuntime : IDisposable
    {
        private int _disposed;

        public JobRuntime(CancellationTokenSource cancellation) => Cancellation = cancellation;

        public CancellationTokenSource Cancellation { get; }

        public Task? Task { get; set; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try
            {
                Cancellation.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
