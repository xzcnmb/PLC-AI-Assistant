using System.Globalization;
using System.Text.Json;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Durable, explicit job state store: one JSON record per job under
/// <c>&lt;StateRoot&gt;\jobs\&lt;jobId&gt;.json</c>, replaced atomically (write a sibling temp file,
/// flush it to disk, then rename over the target) so a reader never observes a half-written record.
/// <para>
/// Every path is derived from the configured <see cref="StateRoot"/> and a validated job id; nothing is
/// ever taken from a caller or from the record itself, and no directory outside the state root is
/// enumerated. A record that cannot be parsed, uses another schema version, contradicts its own state
/// or resolves through a reparse point raises <see cref="ReuseJobStoreException"/> instead of being
/// skipped or guessed (fail closed).
/// </para>
/// </summary>
public sealed class ReuseJobStore
{
    private const string JobsDirectoryName = "jobs";
    private const string RecordExtension = ".json";
    private const string TempExtension = ".tmp";
    private const int MaxRecordBytes = 8 * 1024 * 1024;
    private const int MaxJobIdLength = 64;

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CLOCK$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly JsonDocumentOptions ReaderOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16,
    };

    public ReuseJobStore(string stateRoot)
    {
        StateRoot = NormalizeStateRoot(stateRoot);
        JobsDirectory = EnsureJobsDirectory(StateRoot);
    }

    /// <summary>Canonical absolute state root (trailing separator trimmed, no traversal segments).</summary>
    public string StateRoot { get; }

    /// <summary>Absolute directory that holds exactly the job records written by this store.</summary>
    public string JobsDirectory { get; }

    /// <summary>Absolute path of one job record. The job id is validated before the path is built.</summary>
    public string GetRecordPath(string jobId) => RecordPath(RequireValidJobId(jobId, nameof(jobId)));

    /// <summary>
    /// A job id is a single path segment of <c>[A-Za-z0-9_-]</c> (1-64 characters). Separators, dots,
    /// drive letters, traversal, whitespace, control characters, non-ASCII text and Windows reserved
    /// device names are rejected, so no client value can ever address a path.
    /// </summary>
    public static bool IsValidJobId(string? jobId)
    {
        if (string.IsNullOrEmpty(jobId) || jobId.Length > MaxJobIdLength)
            return false;
        foreach (var character in jobId)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character == '_' || character == '-'))
                return false;
        }
        if (jobId is "." or "..")
            return false;
        return !ReservedDeviceNames.Contains(jobId);
    }

    /// <summary>Validates a caller-supplied job id and returns it unchanged.</summary>
    public static string RequireValidJobId(string? jobId, string parameterName)
    {
        if (!IsValidJobId(jobId))
            throw new ArgumentException(
                "jobId must be 1-64 characters of [A-Za-z0-9_-] and must not be a path, a traversal segment or a reserved device name.",
                parameterName);
        return jobId!;
    }

    /// <summary>Persists one record atomically. Throws <see cref="ReuseJobStoreException"/> on I/O failure.</summary>
    public void Save(ReuseJobRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var jobId = RequireValidJobId(record.JobId, nameof(record));
        var target = RecordPath(jobId);
        var bytes = Serialize(record);
        var temp = Path.Combine(JobsDirectory, jobId + "." + Guid.NewGuid().ToString("N") + TempExtension);
        try
        {
            if (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
                throw new ReuseJobStoreException($"Refusing to overwrite job record '{target}': it is a reparse point.");

            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(target))
                File.Replace(temp, target, destinationBackupFileName: null);
            else
                File.Move(temp, target, overwrite: false);
        }
        catch (ReuseJobStoreException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new ReuseJobStoreException($"Failed to persist job '{jobId}' in state '{record.State}'.", exception);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A leftover temp file is never read back (only <jobId>.json is), so it is not fatal.
            }
        }
    }

    /// <summary>Loads one record, or <c>null</c> when no record exists for that job id.</summary>
    public ReuseJobRecord? Load(string jobId)
    {
        var id = RequireValidJobId(jobId, nameof(jobId));
        var path = RecordPath(id);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            if (Directory.Exists(path))
                throw new ReuseJobStoreException($"Job record path '{path}' is a directory; refusing to read it.");
            return null;
        }

        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new ReuseJobStoreException($"Job record '{path}' is a reparse point; refusing to follow it.");

        byte[] bytes;
        try
        {
            if (info.Length > MaxRecordBytes)
                throw new ReuseJobStoreException($"Job record '{path}' is larger than {MaxRecordBytes} bytes; refusing to load it.");
            bytes = File.ReadAllBytes(path);
        }
        catch (ReuseJobStoreException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ReuseJobStoreException($"Job record '{path}' could not be read.", exception);
        }

        return Deserialize(id, path, bytes);
    }

    /// <summary>
    /// Loads every record in the job directory (top directory only, oldest first). File names that are
    /// not valid job ids (temp files, operator notes) are ignored; a file that is a valid job record
    /// name but unreadable, corrupt or self-contradictory aborts the whole load.
    /// </summary>
    public IReadOnlyList<ReuseJobRecord> LoadAll()
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(JobsDirectory, "*" + RecordExtension, SearchOption.TopDirectoryOnly);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new ReuseJobStoreException($"Job state directory '{JobsDirectory}' could not be enumerated.", exception);
        }

        var records = new List<ReuseJobRecord>(files.Length);
        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!IsValidJobId(name))
                continue;
            var record = Load(name);
            if (record is not null)
                records.Add(record);
        }

        return records
            .OrderBy(record => record.CreatedAt)
            .ThenBy(record => record.JobId, StringComparer.Ordinal)
            .ToArray();
    }

    // ------------------------------------------------------------------ path safety

    private static string NormalizeStateRoot(string stateRoot)
    {
        if (string.IsNullOrWhiteSpace(stateRoot))
            throw new ArgumentException(
                "StateRoot is required: reuse jobs need an explicit, absolute state directory.", nameof(stateRoot));

        var raw = stateRoot.Trim();
        if (raw.IndexOf('\0') >= 0 || raw.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw new ArgumentException("StateRoot contains invalid characters.", nameof(stateRoot));

        if (!Path.IsPathFullyQualified(raw))
            throw new ArgumentException("StateRoot must be an absolute path; relative roots are rejected.", nameof(stateRoot));

        foreach (var segment in raw.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment == "..")
                throw new ArgumentException(
                    "StateRoot must not contain parent-directory traversal ('..').", nameof(stateRoot));
        }

        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException("StateRoot could not be normalized.", nameof(stateRoot), exception);
        }

        if (File.Exists(full))
            throw new ArgumentException("StateRoot points at an existing file, not a directory.", nameof(stateRoot));

        EnsureNoReparsePoint(full);
        return full;
    }

    private static void EnsureNoReparsePoint(string path)
    {
        var current = path;
        while (!string.IsNullOrEmpty(current))
        {
            var info = new DirectoryInfo(current);
            if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException(
                    $"StateRoot crosses a reparse point (symlink or junction): {current}", nameof(path));

            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current));
            if (parent is null || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                break;
            current = parent;
        }
    }

    private static string EnsureJobsDirectory(string stateRoot)
    {
        var jobs = Path.Combine(stateRoot, JobsDirectoryName);
        if (File.Exists(jobs))
            throw new ArgumentException(
                "StateRoot contains a file named 'jobs' where the job directory is required.", nameof(stateRoot));

        try
        {
            Directory.CreateDirectory(jobs);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new ReuseJobStoreException($"Job state directory '{jobs}' could not be created.", exception);
        }

        var info = new DirectoryInfo(jobs);
        if (!info.Exists)
            throw new ReuseJobStoreException($"Job state directory '{jobs}' is missing after creation.");
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new ReuseJobStoreException($"Job state directory '{jobs}' is a reparse point; refusing to use it.");
        return jobs;
    }

    private string RecordPath(string jobId)
    {
        var path = Path.Combine(JobsDirectory, jobId + RecordExtension);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (directory is null ||
            !string.Equals(Path.TrimEndingDirectorySeparator(directory), JobsDirectory, StringComparison.OrdinalIgnoreCase))
        {
            throw new ReuseJobStoreException($"Resolved job record path escapes the job state directory: '{jobId}'.");
        }
        return path;
    }

    // ------------------------------------------------------------------ serialization

    private static byte[] Serialize(ReuseJobRecord record)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", ReuseJobRecord.SchemaVersion);
            writer.WriteString("jobId", record.JobId);
            writer.WriteString("backend", record.Backend);
            writer.WriteString("operation", record.Operation);
            writer.WriteString("state", record.State);
            writer.WriteString("createdAt", FormatTimestamp(record.CreatedAt));
            if (record.StartedAt is { } startedAt)
                writer.WriteString("startedAt", FormatTimestamp(startedAt));
            if (record.CompletedAt is { } completedAt)
                writer.WriteString("completedAt", FormatTimestamp(completedAt));
            if (record.StateReason is { } reason)
                writer.WriteString("stateReason", reason);

            writer.WritePropertyName("arguments");
            WriteElement(writer, record.Arguments, isObject: true);

            if (record.Result is { } result)
            {
                writer.WritePropertyName("result");
                writer.WriteStartObject();
                writer.WriteBoolean("success", result.Success);
                writer.WriteString("code", result.Code ?? string.Empty);
                writer.WriteString("message", result.Message ?? string.Empty);
                writer.WriteBoolean("outcomeUnknown", result.OutcomeUnknown);
                writer.WriteBoolean("nativeCompiled", result.NativeCompiled);
                writer.WritePropertyName("data");
                WriteElement(writer, result.Data, isObject: false);
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNull("result");
            }

            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static void WriteElement(Utf8JsonWriter writer, JsonElement? element, bool isObject)
    {
        if (element is not { } value || value.ValueKind == JsonValueKind.Undefined)
        {
            if (isObject)
                writer.WriteStartObject();
            else
                writer.WriteNullValue();
            if (isObject)
                writer.WriteEndObject();
            return;
        }

        value.WriteTo(writer);
    }

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static ReuseJobRecord Deserialize(string expectedJobId, string path, byte[] bytes)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes, ReaderOptions);
        }
        catch (JsonException exception)
        {
            throw new ReuseJobStoreException($"Job record '{path}' is not valid JSON; refusing to trust it.", exception);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Corrupt(path, "the record must be a JSON object");

            var version = RequireInt32(root, "schemaVersion", path);
            if (version != ReuseJobRecord.SchemaVersion)
                throw Corrupt(path, $"unsupported schemaVersion {version}");

            var jobId = RequireString(root, "jobId", path);
            if (!string.Equals(jobId, expectedJobId, StringComparison.Ordinal))
                throw Corrupt(path, "the jobId field does not match the file name");

            var backend = RequireString(root, "backend", path);
            if (!IsSafeRecordToken(backend))
                throw Corrupt(path, "the backend id is not a valid identifier token");

            var operation = RequireString(root, "operation", path);
            if (!IsSafeRecordToken(operation))
                throw Corrupt(path, "the operation is not a valid identifier token");

            var state = RequireString(root, "state", path);
            if (!ReuseJobStates.IsKnown(state))
                throw Corrupt(path, $"unknown state '{state}'");

            var createdAt = RequireTimestamp(root, "createdAt", path);
            var startedAt = OptionalTimestamp(root, "startedAt", path);
            var completedAt = OptionalTimestamp(root, "completedAt", path);
            var stateReason = OptionalString(root, "stateReason", path);
            var arguments = RequireObject(root, "arguments", path);
            var result = ReadResult(root, path);

            ValidateInvariants(path, state, result, startedAt, completedAt);

            return new ReuseJobRecord(jobId, backend, operation, state, createdAt, arguments)
            {
                StartedAt = startedAt,
                CompletedAt = completedAt,
                Result = result,
                StateReason = stateReason,
            };
        }
    }

    private static void ValidateInvariants(
        string path,
        string state,
        ReuseResult? result,
        DateTimeOffset? startedAt,
        DateTimeOffset? completedAt)
    {
        if (!ReuseJobStates.IsTerminal(state))
        {
            if (result is not null)
                throw Corrupt(path, $"state '{state}' must not carry a result");
            if (completedAt is not null)
                throw Corrupt(path, $"state '{state}' must not carry completedAt");
            if (state == ReuseJobStates.Running && startedAt is null)
                throw Corrupt(path, "state 'running' requires startedAt");
            if (state == ReuseJobStates.Queued && startedAt is not null)
                throw Corrupt(path, "state 'queued' must not carry startedAt");
            return;
        }

        if (result is null)
            throw Corrupt(path, $"terminal state '{state}' must carry a result");
        if (completedAt is null)
            throw Corrupt(path, $"terminal state '{state}' must carry completedAt");

        switch (state)
        {
            case ReuseJobStates.Succeeded:
                if (!result.Success || result.OutcomeUnknown)
                    throw Corrupt(path, "state 'succeeded' requires a certain successful result");
                break;
            case ReuseJobStates.Failed:
                if (result.Success)
                    throw Corrupt(path, "state 'failed' must not carry a successful result");
                if (result.OutcomeUnknown)
                    throw Corrupt(path, "state 'failed' must not carry an unknown outcome; use 'unknown'");
                break;
            case ReuseJobStates.Unknown:
                if (!result.OutcomeUnknown)
                    throw Corrupt(path, "state 'unknown' requires an unknown outcome");
                if (result.Success)
                    throw Corrupt(path, "state 'unknown' must not claim success");
                break;
            case ReuseJobStates.Cancelled:
                if (result.Success)
                    throw Corrupt(path, "state 'cancelled' must not claim success");
                break;
        }
    }

    private static ReuseResult? ReadResult(JsonElement root, string path)
    {
        if (!root.TryGetProperty("result", out var element) || element.ValueKind == JsonValueKind.Null)
            return null;
        if (element.ValueKind != JsonValueKind.Object)
            throw Corrupt(path, "result must be an object or null");

        var success = RequireBoolean(element, "success", path);
        var code = RequireString(element, "code", path);
        var message = RequireString(element, "message", path);
        var outcomeUnknown = RequireBoolean(element, "outcomeUnknown", path);
        var nativeCompiled = RequireBoolean(element, "nativeCompiled", path);

        JsonElement? data = null;
        if (element.TryGetProperty("data", out var dataElement) && dataElement.ValueKind != JsonValueKind.Null)
            data = dataElement.Clone();

        return new ReuseResult(success, code, message, data, outcomeUnknown, nativeCompiled);
    }

    // ------------------------------------------------------------------ strict readers

    private static ReuseJobStoreException Corrupt(string path, string detail) =>
        new($"Job record '{path}' is inconsistent: {detail}. It is not replayed, guessed or skipped.");

    /// <summary>Letters, digits, underscore and hyphen; the shape shared by backend ids and operation names.</summary>
    private static bool IsSafeRecordToken(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxJobIdLength)
            return false;
        foreach (var character in value)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character == '_' || character == '-'))
                return false;
        }
        return true;
    }

    private static JsonElement RequireObject(JsonElement parent, string name, string path)
    {
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Object)
            throw Corrupt(path, $"'{name}' must be a JSON object");
        return element.Clone();
    }

    private static string RequireString(JsonElement parent, string name, string path)
    {
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
            throw Corrupt(path, $"'{name}' must be a JSON string");
        var value = element.GetString();
        if (value is null)
            throw Corrupt(path, $"'{name}' must not be null");
        return value;
    }

    private static string? OptionalString(JsonElement parent, string name, string path)
    {
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
            return null;
        if (element.ValueKind != JsonValueKind.String)
            throw Corrupt(path, $"'{name}' must be a JSON string or null");
        return element.GetString();
    }

    private static int RequireInt32(JsonElement parent, string name, string path)
    {
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Number ||
            !element.TryGetInt32(out var value))
        {
            throw Corrupt(path, $"'{name}' must be a JSON integer");
        }
        return value;
    }

    private static bool RequireBoolean(JsonElement parent, string name, string path)
    {
        if (!parent.TryGetProperty(name, out var element) ||
            element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw Corrupt(path, $"'{name}' must be a JSON boolean");
        }
        return element.GetBoolean();
    }

    private static DateTimeOffset RequireTimestamp(JsonElement parent, string name, string path)
    {
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
            throw Corrupt(path, $"'{name}' must be a round-trip JSON timestamp");
        return ParseTimestamp(element.GetString(), name, path);
    }

    private static DateTimeOffset? OptionalTimestamp(JsonElement parent, string name, string path)
    {
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
            return null;
        if (element.ValueKind != JsonValueKind.String)
            throw Corrupt(path, $"'{name}' must be a round-trip JSON timestamp or null");
        return ParseTimestamp(element.GetString(), name, path);
    }

    private static DateTimeOffset ParseTimestamp(string? value, string name, string path)
    {
        if (value is null ||
            !DateTimeOffset.TryParseExact(
                value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            throw Corrupt(path, $"'{name}' must be an ISO-8601 round-trip timestamp");
        }
        return parsed;
    }
}
