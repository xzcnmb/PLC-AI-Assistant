using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PlcMcp.Server.Governance;

public sealed record EngineeringWorkflowJobExecutionContext(
    string JobId,
    string WorkflowKind,
    string ProjectId,
    string RequestJson,
    Action<int, string> ReportProgress)
{
    public EngineeringArtifactCommitGate? ArtifactCommitGate { get; init; }
}

public delegate Task<string> EngineeringWorkflowJobOperation(
    EngineeringWorkflowJobExecutionContext context,
    CancellationToken cancellationToken);

public sealed record EngineeringWorkflowJobExecutionSnapshot(
    EngineeringWorkflowJob Job,
    string? ResponseJson,
    string? ResponseSha256);

public sealed class EngineeringWorkflowJobExecutionException : Exception
{
    public EngineeringWorkflowJobExecutionException(string code, string message, string path = "jobId") : base(message)
    {
        Code = code;
        Path = path;
    }

    public string Code { get; }
    public string Path { get; }
}

/// <summary>
/// Runs injected offline engineering workflows and persists bounded response JSON separately
/// from the lifecycle record. One executor owns a response root at a time.
/// </summary>
public sealed class EngineeringWorkflowJobExecutor : IAsyncDisposable
{
    public const int MaxResponseJsonBytes = 2_000_000;
    public const int MaxResponseFileBytes = 16_000_000;
    public const int MaxRequestJsonBytes = 2_000_000;
    public const int MaxConcurrentJobs = 32;
    private const string RecoveryError = "Executor restarted while this workflow was pending or running.";

    private static readonly JsonSerializerOptions ResponseOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        MaxDepth = 16
    };

    private readonly EngineeringWorkflowJobStore _store;
    private readonly EngineeringWorkflowJobOperation _operation;
    private readonly string _responseRoot;
    private readonly FileStream _executorLease;
    private readonly ConcurrentDictionary<string, Execution> _active = new(StringComparer.Ordinal);
    private readonly object _activeSync = new();
    private int _disposed;

    private sealed class Execution(EngineeringWorkflowJob job, string requestJson)
    {
        public EngineeringWorkflowJob Job { get; } = job;
        public string RequestJson { get; } = requestJson;
        public object Gate { get; } = new();
        public CancellationTokenSource Cancellation { get; } = new();
        public Task? Task { get; set; }
        public Task<string>? OperationTask { get; set; }
    }

    private sealed record StoredResponse(string SchemaVersion, string JobId, string Sha256, string Content);

    public EngineeringWorkflowJobExecutor(
        EngineeringWorkflowJobStore store,
        string responseRoot,
        EngineeringWorkflowJobOperation operation)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(responseRoot);
        ArgumentNullException.ThrowIfNull(operation);
        _store = store;
        _operation = operation;
        _responseRoot = Path.GetFullPath(responseRoot);
        Directory.CreateDirectory(_responseRoot);

        try
        {
            _executorLease = _store.AcquireExecutorLease();
        }
        catch (IOException ex)
        {
            throw new EngineeringWorkflowJobExecutionException(
                "E_JOB_EXECUTOR_IN_USE",
                $"Another workflow executor owns this response root: {ex.Message}",
                "responseRoot");
        }

        try
        {
            RecoverAbandonedJobs();
        }
        catch
        {
            _executorLease.Dispose();
            throw;
        }
    }

    public EngineeringWorkflowJob Start(string workflowKind, string projectId)
        => Start(workflowKind, projectId, "{}");

    public EngineeringWorkflowJob Start(
        string workflowKind,
        string projectId,
        string requestJson,
        int timeoutMs = EngineeringWorkflowJobStore.DefaultTimeoutMs)
    {
        byte[] requestBytes = ValidateRequest(requestJson);
        lock (_activeSync)
        {
            ThrowIfDisposed();
            if (_active.Count >= MaxConcurrentJobs)
                throw new EngineeringWorkflowJobExecutionException("E_JOB_EXECUTOR_CAPACITY", $"The executor may run at most {MaxConcurrentJobs} workflows concurrently.", "jobId");

            string sourceHash = Convert.ToHexString(SHA256.HashData(requestBytes)).ToLowerInvariant();
            EngineeringWorkflowJob job = _store.CreateJob(workflowKind, projectId, timeoutMs, sourceHash);
            var execution = new Execution(job, requestJson);
            if (!_active.TryAdd(job.JobId, execution))
                throw new EngineeringWorkflowJobExecutionException("E_JOB_EXECUTOR_DUPLICATE", "The generated job id is already active.");

            execution.Task = Task.Run(() => RunAsync(execution));
            return job;
        }
    }

    public EngineeringWorkflowJobExecutionSnapshot? Get(string jobId)
    {
        ThrowIfDisposed();
        EngineeringWorkflowJob? job = _store.GetJob(jobId);
        if (job is null)
            return null;

        if (job.State != EngineeringWorkflowJobState.Succeeded)
            return new EngineeringWorkflowJobExecutionSnapshot(job, null, null);

        StoredResponse response = ReadResponse(job.JobId);
        if (job.ResultHash is not null && !string.Equals(job.ResultHash, response.Sha256, StringComparison.Ordinal))
            throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_HASH", "Response hash does not match the completed job record.", "response");
        return new EngineeringWorkflowJobExecutionSnapshot(job, response.Content, response.Sha256);
    }

    public EngineeringWorkflowJobExecutionSnapshot Cancel(string jobId)
    {
        ThrowIfDisposed();
        Execution? execution = _active.GetValueOrDefault(jobId);
        if (execution is null)
        {
            EngineeringWorkflowJob? existing = _store.GetJob(jobId);
            if (existing is null)
                throw new EngineeringWorkflowJobStoreException("E_JOB_NOT_FOUND", $"Engineering workflow job '{jobId}' was not found.");
            if (IsTerminal(existing.State))
                return SnapshotWithoutResponse(existing);

            throw new EngineeringWorkflowJobExecutionException(
                "E_JOB_EXECUTOR_NOT_ACTIVE",
                "The job is not owned by this executor instance.");
        }

        EngineeringWorkflowJob updated;
        lock (execution.Gate)
        {
            EngineeringWorkflowJob current = _store.GetJob(jobId)
                ?? throw new EngineeringWorkflowJobStoreException("E_JOB_NOT_FOUND", $"Engineering workflow job '{jobId}' was not found.");
            if (IsTerminal(current.State))
                updated = current;
            else
                updated = _store.CancelJob(jobId);

            if (updated.State == EngineeringWorkflowJobState.Cancelled)
                TryCancel(execution.Cancellation);
        }

        return SnapshotWithoutResponse(updated);
    }

    private async Task RunAsync(Execution execution)
    {
        string jobId = execution.Job.JobId;
        try
        {
            lock (execution.Gate)
            {
                if (execution.Cancellation.IsCancellationRequested)
                    return;
                EngineeringWorkflowJob? current = _store.GetJob(jobId);
                if (current is null || current.State != EngineeringWorkflowJobState.Pending)
                    return;
                _store.StartJob(jobId);
            }

            var context = new EngineeringWorkflowJobExecutionContext(
                execution.Job.JobId,
                execution.Job.WorkflowKind,
                execution.Job.ProjectId,
                execution.RequestJson,
                (progress, message) => ReportProgress(execution, progress, message))
            {
                ArtifactCommitGate = (commit, rollback) => CommitArtifact(execution, commit, rollback)
            };
            TimeSpan remaining = execution.Job.DeadlineAt!.Value - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException();
            // Invoke on its own task so a synchronously blocking delegate cannot prevent the deadline.
            execution.OperationTask = Task.Run(() => _operation(context, execution.Cancellation.Token));
            string responseJson = await execution.OperationTask.WaitAsync(remaining, execution.Cancellation.Token).ConfigureAwait(false);
            execution.Cancellation.Token.ThrowIfCancellationRequested();
            byte[] responseBytes = ValidateResponse(responseJson);

            lock (execution.Gate)
            {
                EngineeringWorkflowJob? current = _store.GetJob(jobId);
                if (current is null || current.State != EngineeringWorkflowJobState.Running || execution.Cancellation.IsCancellationRequested)
                    return;
                if (DateTimeOffset.UtcNow >= execution.Job.DeadlineAt)
                    throw new TimeoutException();

                PersistResponse(jobId, responseJson, responseBytes);
                try
                {
                    string resultHash = Convert.ToHexString(SHA256.HashData(responseBytes)).ToLowerInvariant();
                    _store.CompleteJob(jobId, resultHash: resultHash);
                }
                catch
                {
                    DeleteResponse(jobId);
                    throw;
                }
            }
        }
        catch (TimeoutException)
        {
            lock (execution.Gate)
            {
                EngineeringWorkflowJob? current = _store.GetJob(jobId);
                if (current is not null && current.State is EngineeringWorkflowJobState.Pending or EngineeringWorkflowJobState.Running)
                    _store.TimeoutJob(jobId);
                DeleteResponse(jobId);
            }
            TryCancel(execution.Cancellation);
        }
        catch (OperationCanceledException) when (execution.Cancellation.IsCancellationRequested)
        {
            lock (execution.Gate)
            {
                EngineeringWorkflowJob? current = _store.GetJob(jobId);
                if (current is not null && current.State is EngineeringWorkflowJobState.Pending or EngineeringWorkflowJobState.Running)
                {
                    try { _store.CancelJob(jobId); }
                    catch (EngineeringWorkflowJobStoreException) { }
                }
                DeleteResponse(jobId);
            }
        }
        catch (Exception ex)
        {
            lock (execution.Gate)
            {
                EngineeringWorkflowJob? current = null;
                try { current = _store.GetJob(jobId); }
                catch (EngineeringWorkflowJobStoreException) { }
                if (current is not null && current.State is EngineeringWorkflowJobState.Pending or EngineeringWorkflowJobState.Running)
                {
                    try { _store.FailJob(jobId, BoundError(ex.Message)); }
                    catch (EngineeringWorkflowJobStoreException) { }
                }
                DeleteResponse(jobId);
            }
        }
        finally
        {
            if (execution.OperationTask is { IsCompleted: false } operation)
                _ = RetireWhenOperationEndsAsync(execution, operation);
            else
                RetireExecution(execution);
        }
    }

    private async Task RetireWhenOperationEndsAsync(Execution execution, Task operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch (Exception) { /* Observe failures from delegates that outlived their deadline. */ }
        finally { RetireExecution(execution); }
    }

    private void CommitArtifact(Execution execution, Action commit, Action rollback)
    {
        lock (execution.Gate)
        {
            void CheckCanCommit()
            {
                execution.Cancellation.Token.ThrowIfCancellationRequested();
                EngineeringWorkflowJob? current = _store.GetJob(execution.Job.JobId);
                if (current?.State != EngineeringWorkflowJobState.Running)
                    throw new OperationCanceledException("The engineering job no longer accepts artifact commits.");
                if (DateTimeOffset.UtcNow >= current.DeadlineAt)
                    throw new TimeoutException("The engineering job's artifact deadline has expired.");
            }

            CheckCanCommit();
            commit();
            try { CheckCanCommit(); }
            catch
            {
                rollback();
                throw;
            }
        }
    }

    private void RetireExecution(Execution execution)
    {
        _active.TryRemove(execution.Job.JobId, out _);
        execution.Cancellation.Dispose();
    }

    private void ReportProgress(Execution execution, int progressPercent, string message)
    {
        lock (execution.Gate)
        {
            if (execution.Cancellation.IsCancellationRequested)
                return;
            EngineeringWorkflowJob? current = _store.GetJob(execution.Job.JobId);
            if (current is null || current.State != EngineeringWorkflowJobState.Running)
                return;
            _store.ReportProgress(execution.Job.JobId, progressPercent, message);
        }
    }

    private void RecoverAbandonedJobs()
    {
        foreach (EngineeringWorkflowJob job in _store.GetAllJobs())
        {
            if (job.State is not (EngineeringWorkflowJobState.Pending or EngineeringWorkflowJobState.Running))
                continue;
            if (job.DeadlineAt is { } deadline && deadline <= DateTimeOffset.UtcNow)
                _store.TimeoutJob(job.JobId);
            else
                _store.FailJob(job.JobId, RecoveryError);
            DeleteResponse(job.JobId);
        }
    }

    private void PersistResponse(string jobId, string content, byte[] contentBytes)
    {
        string sha256 = Convert.ToHexString(SHA256.HashData(contentBytes)).ToLowerInvariant();
        byte[] envelope = JsonSerializer.SerializeToUtf8Bytes(new StoredResponse("1.0", jobId, sha256, content), ResponseOptions);
        if (envelope.Length > MaxResponseFileBytes)
            throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_SIZE", $"Serialized response envelope exceeds {MaxResponseFileBytes} bytes.", "response");

        string path = GetResponsePath(jobId);
        string tempPath = path + ".tmp_" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
            {
                stream.Write(envelope);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, path, overwrite: false);
        }
        catch (IOException ex)
        {
            throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_WRITE", $"Job response could not be atomically persisted: {ex.Message}", "response");
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    private StoredResponse ReadResponse(string jobId)
    {
        string path = GetResponsePath(jobId);
        if (!File.Exists(path))
            throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_MISSING", "Successful job has no persisted response artifact.", "response");

        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxResponseFileBytes)
                throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_CORRUPT", "Response artifact exceeds its size budget.", "response");
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length > MaxResponseFileBytes)
                throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_CORRUPT", "Response artifact exceeds its size budget.", "response");

            StoredResponse? envelope = JsonSerializer.Deserialize<StoredResponse>(bytes, ResponseOptions);
            if (envelope is null
                || envelope.SchemaVersion != "1.0"
                || envelope.JobId != jobId
                || string.IsNullOrWhiteSpace(envelope.Content))
                throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_CORRUPT", "Response artifact envelope identity or schema is invalid.", "response");

            byte[] contentBytes = EncodeAndValidateResponse(envelope.Content);
            string actualHash = Convert.ToHexString(SHA256.HashData(contentBytes)).ToLowerInvariant();
            if (!string.Equals(actualHash, envelope.Sha256, StringComparison.Ordinal))
                throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_HASH", "Response artifact content hash does not match its envelope.", "response");
            return envelope;
        }
        catch (JsonException ex)
        {
            throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_CORRUPT", $"Response artifact is invalid JSON: {ex.Message}", "response");
        }
    }

    private static byte[] ValidateResponse(string responseJson)
    {
        if (responseJson is null)
            throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_REQUIRED", "Workflow delegate returned a null response.", "response");
        return EncodeAndValidateResponse(responseJson);
    }

    private static byte[] ValidateRequest(string requestJson)
    {
        if (requestJson is null)
            throw new EngineeringWorkflowJobExecutionException("E_JOB_REQUEST_REQUIRED", "Workflow request JSON is required.", "request");

        byte[] bytes;
        try
        {
            bytes = new UTF8Encoding(false, true).GetBytes(requestJson);
            if (bytes.Length == 0 || bytes.Length > MaxRequestJsonBytes)
                throw new EngineeringWorkflowJobExecutionException("E_JOB_REQUEST_SIZE", $"Workflow request must contain 1..{MaxRequestJsonBytes} UTF-8 bytes.", "request");

            using JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new EngineeringWorkflowJobExecutionException("E_JOB_REQUEST_SHAPE", "Workflow request must be a JSON object.", "request");
        }
        catch (EncoderFallbackException ex)
        {
            throw new EngineeringWorkflowJobExecutionException("E_JOB_REQUEST_INVALID", $"Workflow request is not valid Unicode: {ex.Message}", "request");
        }
        catch (JsonException ex)
        {
            throw new EngineeringWorkflowJobExecutionException("E_JOB_REQUEST_INVALID", $"Workflow request is invalid JSON: {ex.Message}", "request");
        }

        return bytes;
    }

    private static byte[] EncodeAndValidateResponse(string responseJson)
    {
        byte[] bytes;
        try
        {
            bytes = new UTF8Encoding(false, true).GetBytes(responseJson);
        }
        catch (EncoderFallbackException ex)
        {
            throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_INVALID", $"Workflow response contains invalid Unicode: {ex.Message}", "response");
        }

        if (bytes.Length is 0 or > MaxResponseJsonBytes)
            throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_SIZE", $"Response JSON must contain 1..{MaxResponseJsonBytes} UTF-8 bytes.", "response");

        try
        {
            using JsonDocument _ = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException ex)
        {
            throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_INVALID", $"Workflow delegate returned invalid JSON: {ex.Message}", "response");
        }
        return bytes;
    }

    private string GetResponsePath(string jobId)
    {
        if (!EngineeringWorkflowJobStore.IsValidJobId(jobId))
            throw new EngineeringWorkflowJobExecutionException("E_JOB_ID", "Job id is not a locally generated engineering workflow id.");
        string path = Path.GetFullPath(Path.Combine(_responseRoot, jobId + ".response.json"));
        string prefix = _responseRoot.EndsWith(Path.DirectorySeparatorChar) ? _responseRoot : _responseRoot + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new EngineeringWorkflowJobExecutionException("E_JOB_RESPONSE_PATH", "Response path escaped the configured response root.", "response");
        return path;
    }

    private void DeleteResponse(string jobId)
    {
        try
        {
            string path = GetResponsePath(jobId);
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EngineeringWorkflowJobExecutionException)
        {
            // Cleanup is best-effort; state remains authoritative and response reads verify the hash.
        }
    }

    private static string BoundError(string value)
    {
        string sanitized = new string(value.Select(c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t' ? ' ' : c).ToArray()).Trim();
        if (sanitized.Length == 0)
            return "Engineering workflow failed without an error message.";
        return sanitized.Length <= EngineeringWorkflowJobStore.MaxErrorChars
            ? sanitized
            : sanitized[..EngineeringWorkflowJobStore.MaxErrorChars];
    }

    private static EngineeringWorkflowJobExecutionSnapshot SnapshotWithoutResponse(EngineeringWorkflowJob job)
        => new(job, null, null);

    private static bool IsTerminal(EngineeringWorkflowJobState state)
        => state is EngineeringWorkflowJobState.Succeeded or EngineeringWorkflowJobState.Failed or EngineeringWorkflowJobState.Cancelled or EngineeringWorkflowJobState.TimedOut;

    private static void TryCancel(CancellationTokenSource cancellation)
    {
        try { cancellation.Cancel(); }
        catch (AggregateException) { }
        catch (ObjectDisposedException) { }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(EngineeringWorkflowJobExecutor));
    }

    public async ValueTask DisposeAsync()
    {
        Execution[] executions;
        lock (_activeSync)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            executions = _active.Values.ToArray();
        }
        try
        {
            foreach (Execution execution in executions)
            {
                lock (execution.Gate)
                {
                    EngineeringWorkflowJob? current = _store.GetJob(execution.Job.JobId);
                    if (current is not null && current.State is EngineeringWorkflowJobState.Pending or EngineeringWorkflowJobState.Running)
                    {
                        try { _store.CancelJob(execution.Job.JobId, "Executor is shutting down."); }
                        catch (EngineeringWorkflowJobStoreException) { }
                    }
                    TryCancel(execution.Cancellation);
                }
            }

            Task[] tasks = executions.Select(execution => execution.Task).OfType<Task>().ToArray();
            if (tasks.Length > 0)
                await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            Task[] operations = executions.Select(execution => execution.OperationTask).OfType<Task>().ToArray();
            if (operations.All(operation => operation.IsCompleted))
                _executorLease.Dispose();
            else
                _ = ReleaseLeaseWhenOperationsEndAsync(operations);
        }
    }

    private async Task ReleaseLeaseWhenOperationsEndAsync(Task[] operations)
    {
        // Keep ownership and concurrency slots while uncooperative delegates are still alive.
        try { await Task.WhenAll(operations).ConfigureAwait(false); }
        catch (Exception) { }
        finally { _executorLease.Dispose(); }
    }
}
