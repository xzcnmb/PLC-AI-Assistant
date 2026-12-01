namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Raised when the persisted job state directory cannot be used safely: an unreadable or corrupt
/// record, an inconsistent record (a state that contradicts its own result), an unsupported schema
/// version, or a record path that is a reparse point or escapes the state directory.
/// The service fails closed: it never guesses, never skips a corrupt record and never replays it.
/// </summary>
public sealed class ReuseJobStoreException : Exception
{
    public ReuseJobStoreException(string message) : base(message) { }

    public ReuseJobStoreException(string message, Exception innerException) : base(message, innerException) { }
}
