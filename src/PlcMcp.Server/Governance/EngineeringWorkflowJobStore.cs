using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PlcMcp.Server.Governance;

public enum EngineeringWorkflowJobState
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Cancelled,
    TimedOut
}

public sealed record EngineeringWorkflowJobEvent(
    int Sequence,
    string Type,
    EngineeringWorkflowJobState State,
    int ProgressPercent,
    DateTimeOffset At,
    string Message);

public sealed record EngineeringWorkflowJob(
    string JobId,
    string WorkflowKind,
    string ProjectId,
    EngineeringWorkflowJobState State,
    int ProgressPercent,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    string? Error,
    IReadOnlyList<EngineeringWorkflowJobEvent> Events)
{
    // Nullable to preserve persisted records from before deadlines were introduced.
    public int? TimeoutMs { get; init; }
    public DateTimeOffset? DeadlineAt { get; init; }
    public string? SourceHash { get; init; }
    public string? ResultHash { get; init; }
}

public sealed class EngineeringWorkflowJobStoreException : Exception
{
    public EngineeringWorkflowJobStoreException(string code, string message, string path = "jobId") : base(message)
    {
        Code = code;
        Path = path;
    }

    public string Code { get; }
    public string Path { get; }
}

/// <summary>
/// Bounded file-backed lifecycle storage for offline engineering workflow jobs.
/// This store records orchestration state only; it does not execute a vendor build.
/// </summary>
public sealed class EngineeringWorkflowJobStore
{
    public const int MaxWorkflowKindChars = 64;
    public const int MaxProjectIdChars = 128;
    public const int MaxErrorChars = 2048;
    public const int MaxEventMessageChars = 512;
    public const int MaxEventsPerJob = 256;
    public const int MaxJobs = 10_000;
    public const int MaxJobFileBytes = 512_000;
    public const int DefaultTimeoutMs = 120_000;
    public const int MaximumTimeoutMs = 600_000;

    private static readonly Regex WorkflowKindPattern = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        MaxDepth = 16
    };

    private readonly string _root;
    private readonly object _sync = new();

    public EngineeringWorkflowJobStore(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = Path.GetFullPath(root);
        Directory.CreateDirectory(_root);
    }

    internal FileStream AcquireExecutorLease()
        => new(Path.Combine(_root, ".workflow-executor.lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);

    public EngineeringWorkflowJob CreateJob(
        string workflowKind,
        string projectId,
        int timeoutMs = DefaultTimeoutMs,
        string? sourceHash = null)
    {
        workflowKind = ValidateWorkflowKind(workflowKind);
        projectId = ValidateProjectId(projectId);
        if (timeoutMs is < 1 or > MaximumTimeoutMs)
            throw new EngineeringWorkflowJobStoreException("E_JOB_TIMEOUT", $"Timeout must be within 1..{MaximumTimeoutMs} milliseconds.", "timeoutMs");
        if (sourceHash is not null && !IsSha256(sourceHash))
            throw new EngineeringWorkflowJobStoreException("E_JOB_HASH", "Source hash must be a lowercase SHA-256 digest.", "sourceHash");
        lock (_sync)
        {
            using var storeLock = AcquireStoreLock();
            if (Directory.EnumerateFiles(_root, "engjob_*.json", SearchOption.TopDirectoryOnly).Take(MaxJobs).Count() >= MaxJobs)
                throw new EngineeringWorkflowJobStoreException("E_JOB_STORE_BUDGET", $"The store may contain at most {MaxJobs} jobs.", "jobId");

            string jobId;
            string path;
            do
            {
                jobId = $"engjob_{Guid.NewGuid():N}";
                path = GetJobPath(jobId);
            }
            while (File.Exists(path));

            DateTimeOffset now = DateTimeOffset.UtcNow;
            var job = new EngineeringWorkflowJob(
                jobId,
                workflowKind,
                projectId,
                EngineeringWorkflowJobState.Pending,
                0,
                now,
                now,
                null,
                null,
                null,
                new[] { NewEvent(1, "created", EngineeringWorkflowJobState.Pending, 0, now, "Engineering workflow job created.") })
            {
                TimeoutMs = timeoutMs,
                DeadlineAt = now.AddMilliseconds(timeoutMs),
                SourceHash = sourceHash
            };
            SaveAtomic(job, createOnly: true);
            return job;
        }
    }

    public EngineeringWorkflowJob? GetJob(string jobId)
    {
        jobId = ValidateJobId(jobId);
        lock (_sync)
        {
            using var storeLock = AcquireStoreLock();
            return Load(jobId);
        }
    }

    public IReadOnlyList<EngineeringWorkflowJob> GetJobs(string projectId, int limit = 100)
    {
        projectId = ValidateProjectId(projectId);
        if (limit is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be within 1..500.");

        lock (_sync)
        {
            using var storeLock = AcquireStoreLock();
            string[] paths = Directory.EnumerateFiles(_root, "engjob_*.json", SearchOption.TopDirectoryOnly)
                .Take(MaxJobs + 1)
                .ToArray();
            if (paths.Length > MaxJobs)
                throw new EngineeringWorkflowJobStoreException("E_JOB_STORE_BUDGET", $"The store may contain at most {MaxJobs} jobs.", "jobId");

            var result = new List<EngineeringWorkflowJob>();
            foreach (string path in paths)
            {
                string fileName = Path.GetFileNameWithoutExtension(path);
                if (!IsValidJobId(fileName))
                    continue;
                EngineeringWorkflowJob? job = Load(fileName);
                if (job is not null && string.Equals(job.ProjectId, projectId, StringComparison.Ordinal))
                    result.Add(job);
            }

            return result.OrderByDescending(job => job.CreatedAt).ThenBy(job => job.JobId, StringComparer.Ordinal).Take(limit).ToArray();
        }
    }

    public IReadOnlyList<EngineeringWorkflowJob> GetAllJobs(int limit = MaxJobs)
    {
        if (limit is < 1 or > MaxJobs)
            throw new ArgumentOutOfRangeException(nameof(limit), $"Limit must be within 1..{MaxJobs}.");

        lock (_sync)
        {
            using var storeLock = AcquireStoreLock();
            string[] paths = Directory.EnumerateFiles(_root, "engjob_*.json", SearchOption.TopDirectoryOnly)
                .Take(MaxJobs + 1)
                .ToArray();
            if (paths.Length > MaxJobs)
                throw new EngineeringWorkflowJobStoreException("E_JOB_STORE_BUDGET", $"The store may contain at most {MaxJobs} jobs.", "jobId");

            var jobs = new List<EngineeringWorkflowJob>(paths.Length);
            foreach (string path in paths)
            {
                string jobId = Path.GetFileNameWithoutExtension(path);
                if (!IsValidJobId(jobId))
                    continue;
                EngineeringWorkflowJob? job = Load(jobId);
                if (job is not null)
                    jobs.Add(job);
            }

            return jobs.OrderByDescending(job => job.CreatedAt).ThenBy(job => job.JobId, StringComparer.Ordinal).Take(limit).ToArray();
        }
    }

    public EngineeringWorkflowJob StartJob(string jobId)
        => Mutate(jobId, job =>
        {
            EnsureState(job, EngineeringWorkflowJobState.Pending, "start");
            DateTimeOffset now = DateTimeOffset.UtcNow;
            return AppendEvent(job with { State = EngineeringWorkflowJobState.Running, StartedAt = now, UpdatedAt = now },
                "started", now, "Engineering workflow job started.");
        });

    public EngineeringWorkflowJob ReportProgress(string jobId, int progressPercent, string message)
        => Mutate(jobId, current =>
        {
            EnsureState(current, EngineeringWorkflowJobState.Running, "progress");
            if (progressPercent is < 0 or > 100)
                throw new EngineeringWorkflowJobStoreException("E_JOB_PROGRESS_RANGE", "Progress must be within 0..100.", "progressPercent");
            if (progressPercent < current.ProgressPercent)
                throw new EngineeringWorkflowJobStoreException("E_JOB_PROGRESS_REGRESSION", "Progress cannot move backwards.", "progressPercent");
            string boundedMessage = ValidateMessage(message, MaxEventMessageChars, "message");
            if (progressPercent == current.ProgressPercent && string.Equals(current.Events[^1].Message, boundedMessage, StringComparison.Ordinal))
                return current;
            if (current.Events.Count >= MaxEventsPerJob - 1)
                throw new EngineeringWorkflowJobStoreException("E_JOB_EVENT_BUDGET", $"Progress updates may use at most {MaxEventsPerJob - 1} lifecycle events so one terminal event remains available.", "events");

            DateTimeOffset now = DateTimeOffset.UtcNow;
            var updated = current with { ProgressPercent = progressPercent, UpdatedAt = now };
            return AppendEvent(updated, "progress", now, boundedMessage);
        });

    public EngineeringWorkflowJob CompleteJob(string jobId, string message = "Engineering workflow job completed.", string? resultHash = null)
        => Mutate(jobId, current =>
        {
            EnsureState(current, EngineeringWorkflowJobState.Running, "complete");
            if (resultHash is not null && !IsSha256(resultHash))
                throw new EngineeringWorkflowJobStoreException("E_JOB_HASH", "Result hash must be a lowercase SHA-256 digest.", "resultHash");
            string boundedMessage = ValidateMessage(message, MaxEventMessageChars, "message");
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (current.DeadlineAt is { } deadline && now >= deadline)
                throw new TimeoutException("Engineering workflow completion exceeded its deadline.");
            EngineeringWorkflowJob updated = current with
            {
                State = EngineeringWorkflowJobState.Succeeded,
                ProgressPercent = 100,
                UpdatedAt = now,
                CompletedAt = now,
                ResultHash = resultHash
            };
            updated = AppendEvent(updated, "completed", now, boundedMessage);
            return updated;
        });

    public EngineeringWorkflowJob FailJob(string jobId, string error)
        => Mutate(jobId, current =>
        {
            EnsureState(current, EngineeringWorkflowJobState.Pending, "fail", EngineeringWorkflowJobState.Running);
            string boundedError = ValidateMessage(error, MaxErrorChars, "error");
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var updated = current with
            {
                State = EngineeringWorkflowJobState.Failed,
                UpdatedAt = now,
                CompletedAt = now,
                Error = boundedError
            };
            return AppendEvent(updated, "failed", now, boundedError);
        });

    public EngineeringWorkflowJob CancelJob(string jobId, string message = "Engineering workflow job cancelled.")
        => Mutate(jobId, current =>
        {
            EnsureState(current, EngineeringWorkflowJobState.Pending, "cancel", EngineeringWorkflowJobState.Running);
            string boundedMessage = ValidateMessage(message, MaxEventMessageChars, "message");
            DateTimeOffset now = DateTimeOffset.UtcNow;
            var updated = current with
            {
                State = EngineeringWorkflowJobState.Cancelled,
                UpdatedAt = now,
                CompletedAt = now
            };
            return AppendEvent(updated, "cancelled", now, boundedMessage);
        });

    public EngineeringWorkflowJob TimeoutJob(string jobId)
        => Mutate(jobId, current =>
        {
            EnsureState(current, EngineeringWorkflowJobState.Pending, "time out", EngineeringWorkflowJobState.Running);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            const string message = "Engineering workflow exceeded its execution deadline.";
            return AppendEvent(current with
            {
                State = EngineeringWorkflowJobState.TimedOut,
                UpdatedAt = now,
                CompletedAt = now,
                Error = message
            }, "timed_out", now, message);
        });

    public static bool IsValidJobId(string? jobId)
        => !string.IsNullOrWhiteSpace(jobId)
            && jobId.Length == 39
            && jobId.StartsWith("engjob_", StringComparison.Ordinal)
            && jobId.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0;

    private EngineeringWorkflowJob Mutate(string jobId, Func<EngineeringWorkflowJob, EngineeringWorkflowJob> transform)
    {
        jobId = ValidateJobId(jobId);
        lock (_sync)
        {
            using var storeLock = AcquireStoreLock();
            EngineeringWorkflowJob current = Load(jobId)
                ?? throw new EngineeringWorkflowJobStoreException("E_JOB_NOT_FOUND", $"Engineering workflow job '{jobId}' was not found.");
            EngineeringWorkflowJob updated = transform(current);
            if (!ReferenceEquals(current, updated))
                SaveAtomic(updated);
            return updated;
        }
    }

    private EngineeringWorkflowJob? Load(string jobId)
    {
        string path = GetJobPath(jobId);
        if (!File.Exists(path))
            return null;
        var info = new FileInfo(path);
        if (info.Length > MaxJobFileBytes)
            throw new EngineeringWorkflowJobStoreException("E_JOB_CORRUPT", $"Job record exceeds {MaxJobFileBytes} bytes.");

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length > MaxJobFileBytes)
                throw new EngineeringWorkflowJobStoreException("E_JOB_CORRUPT", $"Job record exceeds {MaxJobFileBytes} bytes.");
            EngineeringWorkflowJob? job = JsonSerializer.Deserialize<EngineeringWorkflowJob>(bytes, JsonOptions);
            if (job is null || !string.Equals(job.JobId, jobId, StringComparison.Ordinal))
                throw new EngineeringWorkflowJobStoreException("E_JOB_CORRUPT", "Job record identity does not match its file name.");
            ValidateStoredJob(job);
            return job;
        }
        catch (JsonException ex)
        {
            throw new EngineeringWorkflowJobStoreException("E_JOB_CORRUPT", $"Job record is invalid JSON: {ex.Message}");
        }
    }

    private void SaveAtomic(EngineeringWorkflowJob job, bool createOnly = false)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(job, JsonOptions);
        if (bytes.Length > MaxJobFileBytes)
            throw new EngineeringWorkflowJobStoreException("E_JOB_SIZE", $"Serialized job record exceeds {MaxJobFileBytes} bytes.");
        string path = GetJobPath(job.JobId);
        string tempPath = path + ".tmp_" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            if (createOnly)
                File.Move(tempPath, path, overwrite: false);
            else
                File.Replace(tempPath, path, destinationBackupFileName: null);
        }
        catch (IOException ex)
        {
            throw new EngineeringWorkflowJobStoreException("E_JOB_STORE_IO", $"Job record could not be committed atomically: {ex.Message}");
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    private IDisposable AcquireStoreLock()
    {
        string lockPath = Path.Combine(_root, ".store.lock");
        var timer = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new StoreLockScope(new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None));
            }
            catch (IOException) when (timer.Elapsed < TimeSpan.FromSeconds(10))
            {
                Thread.Sleep(10);
            }
            catch (IOException ex)
            {
                throw new EngineeringWorkflowJobStoreException("E_JOB_STORE_LOCK_TIMEOUT", $"Job store lock was not available: {ex.Message}");
            }
        }
    }

    private sealed class StoreLockScope(FileStream stream) : IDisposable
    {
        private FileStream? _stream = stream;
        public void Dispose() => Interlocked.Exchange(ref _stream, null)?.Dispose();
    }

    private static EngineeringWorkflowJob AppendEvent(EngineeringWorkflowJob job, string type, DateTimeOffset at, string message)
    {
        if (job.Events.Count >= MaxEventsPerJob)
            throw new EngineeringWorkflowJobStoreException("E_JOB_EVENT_BUDGET", $"A job may contain at most {MaxEventsPerJob} lifecycle events.", "events");
        var events = job.Events.Append(NewEvent(job.Events.Count + 1, type, job.State, job.ProgressPercent, at, message)).ToArray();
        return job with { Events = events };
    }

    private static EngineeringWorkflowJobEvent NewEvent(int sequence, string type, EngineeringWorkflowJobState state, int progress, DateTimeOffset at, string message)
        => new(sequence, type, state, progress, at, message);

    private static void EnsureState(EngineeringWorkflowJob job, EngineeringWorkflowJobState required, string operation, EngineeringWorkflowJobState? alternate = null)
    {
        if (job.State != required && job.State != alternate)
            throw new EngineeringWorkflowJobStoreException("E_JOB_STATE", $"Cannot {operation} a job in '{job.State}' state.", "state");
    }

    private static string ValidateWorkflowKind(string? workflowKind)
    {
        if (string.IsNullOrWhiteSpace(workflowKind) || workflowKind.Length > MaxWorkflowKindChars || !WorkflowKindPattern.IsMatch(workflowKind))
            throw new EngineeringWorkflowJobStoreException("E_JOB_WORKFLOW_KIND", $"Workflow kind must be a 1..{MaxWorkflowKindChars} character ASCII identifier.", "workflowKind");
        return workflowKind.ToLowerInvariant();
    }

    private static string ValidateProjectId(string? projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId) || projectId.Length > MaxProjectIdChars || projectId.Any(char.IsControl))
            throw new EngineeringWorkflowJobStoreException("E_JOB_PROJECT_ID", $"Project id must contain 1..{MaxProjectIdChars} non-control characters.", "projectId");
        return projectId;
    }

    private static string ValidateMessage(string? value, int maxChars, string path)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxChars || value.Any(char.IsControl) && value.Any(c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t'))
            throw new EngineeringWorkflowJobStoreException("E_JOB_TEXT", $"{path} must contain 1..{maxChars} characters without control characters.", path);
        return value;
    }

    private static string ValidateJobId(string? jobId)
    {
        if (!IsValidJobId(jobId))
            throw new EngineeringWorkflowJobStoreException("E_JOB_ID", "Job id must use the locally generated engjob_<32 lowercase hex> format.");
        return jobId!;
    }

    private static bool IsSha256(string value)
        => value.Length == 64 && value.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;

    private string GetJobPath(string jobId)
        => Path.GetFullPath(Path.Combine(_root, ValidateJobId(jobId) + ".json"));

    private static void ValidateStoredJob(EngineeringWorkflowJob job)
    {
        if (!IsValidJobId(job.JobId)
            || string.IsNullOrWhiteSpace(job.WorkflowKind) || job.WorkflowKind.Length > MaxWorkflowKindChars || !WorkflowKindPattern.IsMatch(job.WorkflowKind)
            || string.IsNullOrWhiteSpace(job.ProjectId) || job.ProjectId.Length > MaxProjectIdChars || job.ProjectId.Any(char.IsControl)
            || job.ProgressPercent is < 0 or > 100
            || !Enum.IsDefined(job.State)
            || job.Events is null
            || job.Events.Count is < 1 or > MaxEventsPerJob
            || job.Error?.Length > MaxErrorChars
            || job.TimeoutMs is < 1 or > MaximumTimeoutMs
            || job.TimeoutMs.HasValue != job.DeadlineAt.HasValue
            || (job.TimeoutMs.HasValue && job.DeadlineAt != job.CreatedAt.AddMilliseconds(job.TimeoutMs.Value))
            || (job.SourceHash is not null && !IsSha256(job.SourceHash))
            || (job.ResultHash is not null && (!IsSha256(job.ResultHash) || job.State != EngineeringWorkflowJobState.Succeeded))
            || job.Error?.Any(c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t') == true)
            throw new EngineeringWorkflowJobStoreException("E_JOB_CORRUPT", "Job record violates stored size, identity, state, or event invariants.");

        for (int i = 0; i < job.Events.Count; i++)
        {
            EngineeringWorkflowJobEvent item = job.Events[i];
            if (item is null
                || item.Sequence != i + 1
                || string.IsNullOrWhiteSpace(item.Type)
                || item.Type.Length > 32
                || string.IsNullOrWhiteSpace(item.Message)
                || item.Message.Length > MaxEventMessageChars
                || item.ProgressPercent is < 0 or > 100
                || !Enum.IsDefined(item.State)
                || item.Message.Any(c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t'))
                throw new EngineeringWorkflowJobStoreException("E_JOB_CORRUPT", "Job event sequence or content is invalid.");
        }
    }
}
