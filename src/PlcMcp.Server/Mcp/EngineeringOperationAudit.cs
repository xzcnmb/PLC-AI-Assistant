using System.Security.Cryptography;
using System.Text.Json;
using PlcMcp.Runtime.Governance;

namespace PlcMcp.Server.Mcp;

/// <summary>
/// Journals offline engineering operations without recording their source text. A failed requested
/// record prevents the handler from running. Terminal records use an uncancelled token so caller
/// cancellation cannot erase the outcome. This wrapper cannot roll back an already published file;
/// if the terminal audit fails, the caller receives an error and the requested record remains.
/// </summary>
internal static class EngineeringOperationAudit
{
    private const int MaxMetadataPayloadChars = 131_072;
    private const string FailureAuditKey = "EngineeringOperationAudit.FailureRecordErrorType";
    private static readonly HashSet<string> KnownStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "draft", "generated", "not_generated", "validated", "failed", "invalid", "unsupported",
        "simulated", "passed", "available", "partial", "exported", "not_found", "accepted",
        "cancelled", "canceled", "timed_out", "succeeded", "persisted", "not_validated", "not_exported", "conflict"
    };
    private static readonly HashSet<string> FailureStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "not_generated", "failed", "invalid", "unsupported", "not_found", "cancelled",
        "canceled", "timed_out", "not_validated", "not_exported", "conflict"
    };

    public static async Task<object> ExecuteAsync(
        string operation,
        JsonElement args,
        CancellationToken ct,
        IAuditLog audit,
        Func<JsonElement, CancellationToken, Task<object>> handler)
    {
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(handler);
        if (string.IsNullOrWhiteSpace(operation) || operation.Length > 64
            || operation.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
            throw new ArgumentException("Operation must contain 1..64 ASCII letters, digits or underscores.", nameof(operation));
        ct.ThrowIfCancellationRequested();

        string inputSha256 = Hash(JsonSerializer.SerializeToUtf8Bytes(args, JsonRpc.SerializerOptions));
        Metadata requested = ReadRequestMetadata(args);
        string invocationId = Guid.NewGuid().ToString("N");
        AuditDetails Details(string status, bool handlerReturned, string? outputSha256 = null,
            Metadata? output = null, string? failureKind = null) => new(
                operation, invocationId, output?.ProjectId ?? requested.ProjectId, inputSha256, outputSha256,
                output?.SchemaVersion ?? requested.SchemaVersion, output?.PromptVersion ?? requested.PromptVersion,
                status, handlerReturned, failureKind);

        await AppendAsync("requested", Details("requested", false), ct).ConfigureAwait(false);
        bool returned = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            object result = await handler(args, ct).ConfigureAwait(false);
            returned = true;
            ct.ThrowIfCancellationRequested();
            byte[] outputBytes = JsonSerializer.SerializeToUtf8Bytes(result, JsonRpc.SerializerOptions);
            using JsonDocument document = JsonDocument.Parse(outputBytes);
            JsonElement output = document.RootElement;
            string status = ReadStatus(output);
            bool failed = HasReportedFailure(output);
            if (failed && !FailureStatuses.Contains(status)) status = "failed";
            await AppendAsync(failed ? "failed" : "completed",
                Details(status, true, Hash(outputBytes), ReadMetadata(output)), CancellationToken.None).ConfigureAwait(false);
            return result;
        }
        catch (Exception error)
        {
            // Preserve the handler (or terminal-audit) exception even if the failure record also fails.
            // The exception message may contain source or credentials and is never sent to the log.
            string failureKind = error is OperationCanceledException ? "cancelled" : returned ? "completion_failed" : "handler_failed";
            try
            {
                await AppendAsync("failed", Details(failureKind, returned, failureKind: failureKind), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception auditError)
            {
                error.Data[FailureAuditKey] = auditError.GetType().FullName;
            }
            throw;
        }

        async ValueTask AppendAsync(string phase, AuditDetails details, CancellationToken token)
        {
            await audit.AppendAsync("engineering_operation_" + phase, details.ProjectId ?? "engineering",
                "mcp", operation, JsonSerializer.SerializeToElement(details, JsonRpc.SerializerOptions), token).ConfigureAwait(false);
        }
    }

    private static Metadata ReadRequestMetadata(JsonElement args)
    {
        Metadata outer = ReadMetadata(args);
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("payload", out JsonElement payload))
            return outer;
        if (payload.ValueKind == JsonValueKind.Object)
        {
            if (payload.GetRawText().Length > MaxMetadataPayloadChars) return outer;
            Metadata inner = ReadMetadata(payload);
            return new(outer.ProjectId ?? inner.ProjectId, outer.SchemaVersion ?? inner.SchemaVersion,
                outer.PromptVersion ?? inner.PromptVersion);
        }
        if (payload.ValueKind != JsonValueKind.String) return outer;
        string? text = payload.GetString();
        if (string.IsNullOrEmpty(text) || text.Length > MaxMetadataPayloadChars) return outer;
        try
        {
            using JsonDocument document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 });
            Metadata inner = ReadMetadata(document.RootElement);
            return new(outer.ProjectId ?? inner.ProjectId, outer.SchemaVersion ?? inner.SchemaVersion,
                outer.PromptVersion ?? inner.PromptVersion);
        }
        catch (JsonException)
        {
            // Argument validation belongs to the handler; malformed input still has a requested hash.
            return outer;
        }
    }

    private static Metadata ReadMetadata(JsonElement value)
    {
        string? projectId = ReadText(value, "projectId", 128);
        string? schemaVersion = ReadVersion(value, "schemaVersion");
        string? promptVersion = ReadVersion(value, "promptVersion");
        foreach (string property in new[] { "expandedProject", "project", "request", "proposal", "program", "ladder" })
        {
            if (!TryObject(value, property, out JsonElement nested)) continue;
            projectId ??= ReadText(nested, "projectId", 128);
            schemaVersion ??= ReadVersion(nested, "schemaVersion");
            promptVersion ??= ReadVersion(nested, "promptVersion");
        }
        return new(projectId, schemaVersion, promptVersion);
    }

    private static string ReadStatus(JsonElement value)
    {
        string? status = ReadText(value, "status", 32);
        return status is not null && KnownStatuses.Contains(status) ? status.ToLowerInvariant() : "returned";
    }

    private static bool HasReportedFailure(JsonElement output)
    {
        // Render responses have no top-level status; a successful simulation can independently fail
        // to export or persist its report. Inspect only these fixed response sections, never arbitrary
        // project/source JSON or recursively nested data. Diagnostics are already bounded by handlers.
        if (IsFalse(output, "irValidated") || SectionFailed(output)) return true;
        foreach (string section in new[] { "result", "svgPreview", "simulationResultPersistence", "simulationReport" })
            if (TryObject(output, section, out JsonElement nested) && SectionFailed(nested)) return true;
        return false;
    }

    private static bool SectionFailed(JsonElement section)
    {
        if (IsFalse(section, "passed") || IsTrue(section, "isError")
            || IsFailureStatus(section, "status") || IsFailureStatus(section, "persistenceStatus")) return true;
        if (section.ValueKind != JsonValueKind.Object || !section.TryGetProperty("diagnostics", out JsonElement diagnostics)
            || diagnostics.ValueKind != JsonValueKind.Array) return false;
        foreach (JsonElement diagnostic in diagnostics.EnumerateArray())
            if (string.Equals(ReadText(diagnostic, "severity", 32), "Error", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool IsFailureStatus(JsonElement value, string property)
    {
        string? status = ReadText(value, property, 32);
        return status is not null && FailureStatuses.Contains(status);
    }

    private static bool TryObject(JsonElement value, string name, out JsonElement result)
    {
        result = default;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out result)
            && result.ValueKind == JsonValueKind.Object;
    }

    private static bool IsTrue(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.True;

    private static bool IsFalse(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.False;

    private static string? ReadText(JsonElement value, string name, int maximum)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out JsonElement property)
            || property.ValueKind != JsonValueKind.String)
            return null;
        string? text = property.GetString();
        return string.IsNullOrWhiteSpace(text) || text.Length > maximum || text.Any(char.IsControl) ? null : text;
    }

    private static string? ReadVersion(JsonElement value, string name)
    {
        string? text = ReadText(value, name, 64);
        return text is not null && text.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-') ? text : null;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private sealed record Metadata(string? ProjectId, string? SchemaVersion, string? PromptVersion);
    private sealed record AuditDetails(
        string Operation, string InvocationId, string? ProjectId, string InputSha256, string? OutputSha256,
        string? SchemaVersion, string? PromptVersion, string Status, bool HandlerReturned, string? FailureKind,
        bool IsVendorNative = false, string VendorCompile = "not_run");
}
