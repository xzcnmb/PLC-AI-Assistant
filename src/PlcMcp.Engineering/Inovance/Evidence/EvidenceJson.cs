using System.Text.Json;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Bounded, fail-closed access to the raw upstream build report (the upstream <c>data</c> object,
/// never a <see cref="ReuseResult"/> envelope). Every accessor throws <see cref="EvidenceFailure"/>
/// instead of guessing, and every collection/string is size limited.
/// </summary>
internal static class EvidenceJson
{
    public const int MaxPasses = 256;
    public const int MaxDiagnostics = 1024;
    public const int MaxBlocks = 4096;
    public const int MaxArtifacts = 128;
    public const int MaxGeneratedEntries = 256;
    public const int MaxStringLength = 8192;
    public const long MaxArtifactBytes = 256L * 1024 * 1024;

    private static readonly HashSet<string> RecognizedSeverities = new(StringComparer.OrdinalIgnoreCase)
    {
        // "text" is the InoProShop driver's label for textual (non-diagnostic) messages; "message" is
        // the CODESYS generic category. Both are benign and must not be mistaken for a hidden error.
        "error", "fatal", "unknown", "warning", "info", "information", "hint", "note", "message", "text",
    };

    public static void RequireObject(JsonElement element, string what)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new EvidenceFailure("report_not_object", $"{what} must be a JSON object, got {element.ValueKind}");
        }
    }

    /// <summary>Case-insensitive lookup that refuses duplicate (ambiguous) properties.</summary>
    public static bool TryGet(JsonElement obj, string name, out JsonElement value)
    {
        JsonElement? found = null;
        var matches = 0;
        foreach (var property in obj.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matches++;
            if (matches == 1)
            {
                found = property.Value;
            }
        }

        if (matches > 1)
        {
            throw new EvidenceFailure("report_ambiguous_property", $"property '{name}' appears {matches} times");
        }

        value = found ?? default;
        return found.HasValue;
    }

    public static JsonElement Require(JsonElement obj, string name)
    {
        if (!TryGet(obj, name, out var value))
        {
            throw new EvidenceFailure("report_field_missing", $"required property '{name}' is missing");
        }

        return value;
    }

    public static bool RequireBool(JsonElement obj, string name)
    {
        var value = Require(obj, name);
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new EvidenceFailure("report_invalid_field", $"'{name}' must be a JSON boolean, got {value.ValueKind}"),
        };
    }

    public static int RequireInt(JsonElement obj, string name, int min, int max)
    {
        var value = Require(obj, name);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
        {
            throw new EvidenceFailure("report_invalid_field", $"'{name}' must be an integer, got {value.ValueKind}");
        }

        if (number < min || number > max)
        {
            throw new EvidenceFailure("report_limit_exceeded", $"'{name}' value {number} is outside [{min},{max}]");
        }

        return number;
    }

    public static int? OptionalInt(JsonElement obj, string name, int min, int max)
    {
        if (!TryGet(obj, name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
        {
            throw new EvidenceFailure("report_invalid_field", $"'{name}' must be an integer, got {value.ValueKind}");
        }

        if (number < min || number > max)
        {
            throw new EvidenceFailure("report_limit_exceeded", $"'{name}' value {number} is outside [{min},{max}]");
        }

        return number;
    }

    public static string RequireString(JsonElement obj, string name)
    {
        return ReadString(Require(obj, name), name, allowEmpty: false);
    }

    public static string? OptionalString(JsonElement obj, string name)
    {
        if (!TryGet(obj, name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return ReadString(value, name, allowEmpty: true);
    }

    public static string? OptionalSha256(JsonElement obj, string name)
    {
        var text = OptionalString(obj, name);
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (!IsSha256(text))
        {
            throw new EvidenceFailure("report_invalid_field", $"'{name}' is not a 64 character hexadecimal SHA-256");
        }

        return text;
    }
    /// <summary>Absent, null or non-boolean yields null; only an explicit JSON boolean is returned.</summary>
    public static bool? OptionalBool(JsonElement obj, string name)
    {
        if (!TryGet(obj, name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new EvidenceFailure("report_invalid_field", $"'{name}' must be a JSON boolean, got {value.ValueKind}"),
        };
    }

    public static string ReadString(JsonElement value, string what, bool allowEmpty)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new EvidenceFailure("report_invalid_field", $"{what} must be a string, got {value.ValueKind}");
        }

        var text = value.GetString() ?? string.Empty;
        if (text.Length > MaxStringLength)
        {
            throw new EvidenceFailure("report_limit_exceeded", $"{what} exceeds {MaxStringLength} characters");
        }

        if (!allowEmpty && text.Trim().Length == 0)
        {
            throw new EvidenceFailure("report_invalid_field", $"{what} must not be empty");
        }

        return text;
    }

    public static IReadOnlyList<string> RequireStringArray(JsonElement obj, string name, int maxCount, bool allowEmpty)
    {
        var value = Require(obj, name);
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new EvidenceFailure("report_invalid_field", $"'{name}' must be a JSON array, got {value.ValueKind}");
        }

        var count = value.GetArrayLength();
        if (count > maxCount)
        {
            throw new EvidenceFailure("report_limit_exceeded", $"'{name}' has {count} entries, limit is {maxCount}");
        }

        if (!allowEmpty && count == 0)
        {
            throw new EvidenceFailure("report_invalid_field", $"'{name}' must not be empty");
        }

        var list = new List<string>(count);
        foreach (var item in value.EnumerateArray())
        {
            list.Add(ReadString(item, name, allowEmpty: false));
        }

        return list;
    }

    /// <summary>Absent or null yields null; a present array is validated like <see cref="RequireStringArray"/>.</summary>
    public static IReadOnlyList<string>? OptionalStringArray(JsonElement obj, string name, int maxCount)
    {
        if (!TryGet(obj, name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new EvidenceFailure("report_invalid_field", $"'{name}' must be a JSON array, got {value.ValueKind}");
        }

        var count = value.GetArrayLength();
        if (count > maxCount)
        {
            throw new EvidenceFailure("report_limit_exceeded", $"'{name}' has {count} entries, limit is {maxCount}");
        }

        if (count == 0)
        {
            throw new EvidenceFailure("report_invalid_field", $"'{name}' must not be empty when present");
        }

        var list = new List<string>(count);
        foreach (var item in value.EnumerateArray())
        {
            list.Add(ReadString(item, name, allowEmpty: false));
        }

        return list;
    }

    public static JsonElement RequireArray(JsonElement obj, string name, int maxCount)
    {
        var value = Require(obj, name);
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new EvidenceFailure("report_invalid_field", $"'{name}' must be a JSON array, got {value.ValueKind}");
        }

        var count = value.GetArrayLength();
        if (count > maxCount)
        {
            throw new EvidenceFailure("report_limit_exceeded", $"'{name}' has {count} entries, limit is {maxCount}");
        }

        return value;
    }

    public static bool TryGetObject(JsonElement obj, string name, out JsonElement value)
    {
        if (!TryGet(obj, name, out value) || value.ValueKind == JsonValueKind.Null)
        {
            value = default;
            return false;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new EvidenceFailure("report_invalid_field", $"'{name}' must be a JSON object, got {value.ValueKind}");
        }

        return true;
    }

    /// <summary>
    /// Finds the first present array among <paramref name="names"/>; absent/null yields null.
    /// A present but non-array value is an invalid report.
    /// </summary>
    public static JsonElement? FindArray(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGet(obj, name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (value.ValueKind != JsonValueKind.Array)
            {
                throw new EvidenceFailure("report_invalid_field", $"'{name}' must be a JSON array, got {value.ValueKind}");
            }

            return value;
        }

        return null;
    }

    /// <summary>
    /// Parses the upstream diagnostics array. Fails closed on fatal/unknown severities and on
    /// unrecognized severity names; counts <c>error</c> entries so the caller can compare them with
    /// the reported error count.
    /// </summary>
    public static IReadOnlyList<ReuseDiagnostic> RequireDiagnostics(
        JsonElement obj,
        string name,
        out int errorCount,
        CancellationToken cancellationToken)
    {
        var array = RequireArray(obj, name, MaxDiagnostics);
        var diagnostics = new List<ReuseDiagnostic>(array.GetArrayLength());
        errorCount = 0;
        foreach (var item in array.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireObject(item, $"{name}[]");
            var severity = ReadString(Require(item, "severity"), $"{name}[].severity", allowEmpty: false);
            if (!RecognizedSeverities.Contains(severity))
            {
                throw new EvidenceFailure(
                    "diagnostics_severity_unknown",
                    $"unrecognized diagnostic severity '{severity}'");
            }

            if (string.Equals(severity, "fatal", StringComparison.OrdinalIgnoreCase))
            {
                throw new EvidenceFailure("diagnostics_fatal", "upstream reported a fatal diagnostic");
            }

            if (string.Equals(severity, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                throw new EvidenceFailure("diagnostics_severity_unknown", "upstream reported an explicitly unknown diagnostic severity");
            }

            if (string.Equals(severity, "error", StringComparison.OrdinalIgnoreCase))
            {
                errorCount++;
            }

            diagnostics.Add(new ReuseDiagnostic(
                severity.ToLowerInvariant(),
                ReadDiagnosticText(item),
                OptionalString(item, "file"),
                OptionalInt(item, "line", 0, int.MaxValue),
                OptionalString(item, "block"),
                OptionalString(item, "rawDiagnostic")));
        }

        return diagnostics;
    }

    public static bool IsSha256(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static string ReadDiagnosticText(JsonElement item)
    {
        foreach (var name in new[] { "message", "text", "rawDiagnostic" })
        {
            if (TryGet(item, name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                return ReadString(value, name, allowEmpty: true);
            }
        }

        return string.Empty;
    }
}
