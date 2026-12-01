namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Frozen job state strings persisted by <see cref="ReuseJobService"/>. The state, not the
/// <see cref="ReuseResult.Success"/> flag, is the authoritative statement about a job:
/// <list type="bullet">
/// <item><c>queued</c>: persisted request, nothing dispatched yet.</item>
/// <item><c>running</c>: dispatched to exactly one backend; the backend owns the side effects.</item>
/// <item><c>succeeded</c>: the backend returned a certain success (<c>outcomeUnknown=false</c>).</item>
/// <item><c>failed</c>: the backend returned a certain failure; nothing is retried.</item>
/// <item><c>unknown</c>: timeout, output limit, cancellation while running, an unexpected backend
/// fault, or an interrupted service. The operation may have partially executed; never retried and
/// never reported as success.</item>
/// <item><c>cancelled</c>: cancelled while still queued, so nothing was executed.</item>
/// </list>
/// </summary>
public static class ReuseJobStates
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Unknown = "unknown";
    public const string Cancelled = "cancelled";

    /// <summary>True for every state this build can persist and reload.</summary>
    public static bool IsKnown(string? state) =>
        state is Queued or Running or Succeeded or Failed or Unknown or Cancelled;

    /// <summary>True once a job can no longer change state.</summary>
    public static bool IsTerminal(string? state) =>
        state is Succeeded or Failed or Unknown or Cancelled;

    /// <summary>
    /// True for <c>queued</c>/<c>running</c>. Such a record found on disk belongs to a previous
    /// process: it is recovered as <c>unknown</c> and never replayed.
    /// </summary>
    public static bool IsUnfinished(string? state) => state is Queued or Running;
}
