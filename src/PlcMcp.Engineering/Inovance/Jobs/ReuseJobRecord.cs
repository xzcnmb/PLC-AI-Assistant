using System.Text.Json;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Persisted job record (schema version 1). Identity fields are immutable; the lifecycle fields are
/// owned by <see cref="ReuseJobService"/> and only ever mutated while it holds its internal lock, so a
/// record instance is never handed to a caller — <see cref="ToInfo"/> projects an immutable snapshot.
/// </summary>
public sealed class ReuseJobRecord
{
    /// <summary>Current on-disk schema version; any other value is rejected (fail closed).</summary>
    public const int SchemaVersion = 1;

    public ReuseJobRecord(
        string jobId,
        string backend,
        string operation,
        string state,
        DateTimeOffset createdAt,
        JsonElement arguments)
    {
        JobId = jobId;
        Backend = backend;
        Operation = operation;
        State = state;
        CreatedAt = createdAt;
        Arguments = arguments;
    }

    public string JobId { get; }

    public string Backend { get; }

    public string Operation { get; }

    /// <summary>One of <see cref="ReuseJobStates"/>.</summary>
    public string State { get; set; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Cloned request arguments; never a live document owned by a caller.</summary>
    public JsonElement Arguments { get; }

    /// <summary>Terminal result, or <c>null</c> while the job is queued or running.</summary>
    public ReuseResult? Result { get; set; }

    /// <summary>Short, non-sensitive explanation of the last state transition (for example <c>cancel_requested</c>).</summary>
    public string? StateReason { get; set; }

    /// <summary>Immutable snapshot for the public API. <see cref="ReuseJobInfo.State"/> is authoritative.</summary>
    public ReuseJobInfo ToInfo() =>
        new(JobId, Backend, Operation, State, CreatedAt, CompletedAt, Result);
}
