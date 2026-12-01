using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// One vendor component declared by the pinned AutoShop native <c>profile.json</c>.
/// <paramref name="DeclaredName"/> keeps the exact JSON key (evidence), while
/// <paramref name="RelativePath"/> is the normalized, slash-separated relative path that was
/// validated against the path-safety rules.
/// </summary>
internal sealed record AutoShopProfileFile(string DeclaredName, string RelativePath, string Sha256);

/// <summary>
/// Strictly parsed, read-only view of the pinned upstream profile
/// (<c>tools/InovanceAutoShop/upstream/src/autoshop_mcp/native/profile.json</c>, MIT AutoShop
/// revision 3b511a9be8b7b814223d96f1a84feb73181977a4). Only the documented schema is accepted:
/// <c>profile</c> (identity + version evidence), <c>mfc_sha256</c>, and <c>files</c>
/// (relative path -&gt; lowercase SHA-256). Nothing is normalized to make a mismatch pass.
/// </summary>
internal sealed record AutoShopNativeProfile(
    string ProfileId,
    string Model,
    string VendorVersion,
    string LocalRevision,
    string MfcSha256,
    IReadOnlyList<AutoShopProfileFile> Files,
    string ProfileSha256,
    long ProfileLength);

/// <summary>Outcome of parsing a profile document; <see cref="Profile"/> is null on any failure.</summary>
internal sealed record AutoShopProfileParseResult(
    AutoShopNativeProfile? Profile,
    string Code,
    string Message,
    IReadOnlyList<string> Problems)
{
    internal bool Success => Profile is not null;

    internal static AutoShopProfileParseResult Ok(AutoShopNativeProfile profile) =>
        new(profile, "ok", string.Empty, Array.Empty<string>());

    internal static AutoShopProfileParseResult Fail(string code, string message, IReadOnlyList<string> problems) =>
        new(null, code, message, problems);
}

/// <summary>
/// Parser for the pinned AutoShop native profile. Fail-closed by construction: an unknown
/// property, an unsafe path, a short/non-hex digest, a duplicate entry, or an unparsable
/// identity rejects the whole document instead of being skipped.
/// </summary>
internal static class AutoShopNativeProfileReader
{
    /// <summary>Upper bound for the profile document itself (the pinned file is 492 bytes).</summary>
    internal const int MaxProfileBytes = 1024 * 1024;

    /// <summary>
    /// Pinned identity grammar: <c>&lt;model&gt;-&lt;vendor version&gt;-local-&lt;revision&gt;</c>,
    /// for example <c>h3u-4.10.2.4-local-1</c>. The version evidence the runtime gate needs
    /// (model family, vendor version, local revision) comes from this identifier because the
    /// pinned schema has no separate version property.
    /// </summary>
    private static readonly Regex IdentityPattern = new(
        @"^(?<model>[a-z][a-z0-9]{0,15})-(?<version>[0-9]+(?:\.[0-9]+){1,3})-local-(?<revision>[0-9]{1,3})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Sha256Pattern = new(
        @"^[0-9a-f]{64}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex DriveLetterPattern = new(
        @"^[A-Za-z]:",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Required top-level properties of the pinned schema.</summary>
    private static readonly HashSet<string> RequiredProperties = new(StringComparer.Ordinal)
    {
        "profile",
        "mfc_sha256",
        "files",
    };

    /// <summary>
    /// Optional redundant evidence properties. Accepted only when they agree with the identity;
    /// any other property is treated as an unknown schema and rejected (fail closed).
    /// </summary>
    private static readonly HashSet<string> OptionalEvidenceProperties = new(StringComparer.Ordinal)
    {
        "version",
        "model",
        "supported_model",
        "vendor_version",
    };

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private const int MaxRelativePathLength = 260;

    /// <summary>
    /// Parses an already-read profile document. <paramref name="profileSha256"/> and
    /// <paramref name="profileLength"/> are the digest/length of the same bytes, recorded as
    /// evidence so a caller can pin the exact profile revision it validated.
    /// </summary>
    internal static AutoShopProfileParseResult Read(ReadOnlyMemory<byte> content, string profileSha256, long profileLength)
    {
        if (content.IsEmpty)
            return AutoShopProfileParseResult.Fail("profile_invalid_json",
                "Native profile document is empty.", new[] { "profile document is empty" });

        if (content.Length > MaxProfileBytes)
            return AutoShopProfileParseResult.Fail("profile_too_large",
                $"Native profile document exceeds {MaxProfileBytes} bytes.",
                new[] { $"profile length {content.Length} > {MaxProfileBytes}" });

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException ex)
        {
            return AutoShopProfileParseResult.Fail("profile_invalid_json",
                "Native profile JSON cannot be parsed: " + ex.Message,
                new[] { "invalid JSON: " + ex.Message });
        }

        using (document)
        {
            var root = document.RootElement;
            var problems = new List<string>();

            if (root.ValueKind != JsonValueKind.Object)
                return AutoShopProfileParseResult.Fail("profile_schema_invalid",
                    "Native profile root must be a JSON object.",
                    new[] { "root element is " + root.ValueKind });

            // ---- schema allow-list -------------------------------------------------------
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (RequiredProperties.Contains(property.Name) || OptionalEvidenceProperties.Contains(property.Name))
                {
                    if (!seen.Add(property.Name))
                        problems.Add("duplicate property: " + property.Name);
                    continue;
                }

                problems.Add("unknown property: " + property.Name);
            }

            foreach (var required in RequiredProperties)
            {
                if (!seen.Contains(required))
                    problems.Add("missing property: " + required);
            }

            if (problems.Count > 0)
                return AutoShopProfileParseResult.Fail("profile_schema_invalid",
                    "Native profile does not match the pinned schema: " + string.Join("; ", problems) + ".",
                    problems);

            // ---- identity + version evidence ---------------------------------------------
            var profileId = ReadString(root, "profile");
            if (profileId is null || profileId.Trim().Length == 0)
                return AutoShopProfileParseResult.Fail("profile_identity_invalid",
                    "Native profile identity ('profile') is missing or not a string.",
                    new[] { "'profile' is missing or not a non-empty string" });

            profileId = profileId.Trim();
            var identity = IdentityPattern.Match(profileId);
            if (!identity.Success)
                return AutoShopProfileParseResult.Fail("profile_identity_invalid",
                    "Native profile identity '" + profileId + "' is not of the form <model>-<version>-local-<revision>.",
                    new[] { "identity grammar mismatch: " + profileId });

            var model = identity.Groups["model"].Value;
            var vendorVersion = identity.Groups["version"].Value;
            var localRevision = identity.Groups["revision"].Value;

            foreach (var optional in OptionalEvidenceProperties)
            {
                var declared = ReadString(root, optional);
                if (declared is null)
                {
                    if (root.TryGetProperty(optional, out var raw) && raw.ValueKind != JsonValueKind.Null)
                        problems.Add($"optional evidence '{optional}' is not a string");
                    continue;
                }

                var trimmed = declared.Trim();
                bool agrees = optional switch
                {
                    "version" or "vendor_version" => string.Equals(trimmed, vendorVersion, StringComparison.Ordinal),
                    "model" or "supported_model" => string.Equals(trimmed, model, StringComparison.OrdinalIgnoreCase),
                    _ => false,
                };

                if (!agrees)
                    problems.Add($"optional evidence '{optional}' = '{trimmed}' contradicts identity '{profileId}'");
            }

            if (problems.Count > 0)
                return AutoShopProfileParseResult.Fail("profile_version_evidence_mismatch",
                    "Native profile version evidence contradicts its identity: " + string.Join("; ", problems) + ".",
                    problems);

            // ---- MFC runtime digest ------------------------------------------------------
            var mfcSha = ReadString(root, "mfc_sha256");
            if (mfcSha is null)
                return AutoShopProfileParseResult.Fail("profile_hash_format_invalid",
                    "Native profile 'mfc_sha256' is missing or not a string.",
                    new[] { "'mfc_sha256' is missing or not a string" });

            mfcSha = mfcSha.Trim();
            if (!Sha256Pattern.IsMatch(mfcSha))
                return AutoShopProfileParseResult.Fail("profile_hash_format_invalid",
                    "Native profile 'mfc_sha256' is not a lowercase 64-character hex SHA-256 digest.",
                    new[] { "invalid mfc_sha256: " + Describe(mfcSha) });

            // ---- declared files ----------------------------------------------------------
            if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
                return AutoShopProfileParseResult.Fail("profile_schema_invalid",
                    "Native profile 'files' must be a JSON object.",
                    new[] { "'files' is missing or not an object" });

            var entries = new List<AutoShopProfileFile>();
            var byPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var unsafePaths = new List<string>();
            var badDigests = new List<string>();
            var duplicates = new List<string>();

            foreach (var file in files.EnumerateObject())
            {
                var declaredName = file.Name;
                if (file.Value.ValueKind != JsonValueKind.String)
                {
                    badDigests.Add(declaredName + ": value is not a string");
                    continue;
                }

                var declaredSha = (file.Value.GetString() ?? string.Empty).Trim();
                if (!Sha256Pattern.IsMatch(declaredSha))
                {
                    badDigests.Add(declaredName + ": " + Describe(declaredSha));
                    continue;
                }

                if (!TryNormalizeRelativePath(declaredName, out var normalized, out var reason))
                {
                    unsafePaths.Add(declaredName + ": " + reason);
                    continue;
                }

                if (byPath.TryGetValue(normalized, out var previousDeclared))
                {
                    duplicates.Add($"{normalized} (declared as '{previousDeclared}' and '{declaredName}')");
                    continue;
                }

                byPath[normalized] = declaredName;
                entries.Add(new AutoShopProfileFile(declaredName, normalized, declaredSha));
            }

            // Unsafe paths and bad digests are reported first: they are the strongest signals
            // and must never be diluted by a later "everything else matched" summary.
            if (unsafePaths.Count > 0)
                return AutoShopProfileParseResult.Fail("profile_path_unsafe",
                    "Native profile declares unsafe or malformed relative paths: " + string.Join("; ", unsafePaths) + ".",
                    unsafePaths);

            if (badDigests.Count > 0)
                return AutoShopProfileParseResult.Fail("profile_hash_format_invalid",
                    "Native profile declares malformed SHA-256 digests: " + string.Join("; ", badDigests) + ".",
                    badDigests);

            if (duplicates.Count > 0)
                return AutoShopProfileParseResult.Fail("profile_file_duplicate",
                    "Native profile declares the same component more than once: " + string.Join("; ", duplicates) + ".",
                    duplicates);

            if (entries.Count == 0)
                return AutoShopProfileParseResult.Fail("profile_files_empty",
                    "Native profile declares no vendor components.",
                    new[] { "'files' is empty" });

            var profile = new AutoShopNativeProfile(
                profileId,
                model,
                vendorVersion,
                localRevision,
                mfcSha,
                entries,
                profileSha256,
                profileLength);

            return AutoShopProfileParseResult.Ok(profile);
        }
    }

    /// <summary>
    /// Validates a declared component path and returns its normalized (slash separated,
    /// lowercase-free) form. Rejects rooted paths, drive letters, UNC prefixes, <c>..</c> and
    /// <c>.</c> segments, empty segments, alternate-data-stream colons, wildcards, control
    /// characters, trailing dots/spaces, and Windows reserved device names.
    /// </summary>
    internal static bool TryNormalizeRelativePath(string declared, out string normalized, out string reason)
    {
        normalized = string.Empty;
        reason = string.Empty;

        if (string.IsNullOrWhiteSpace(declared))
        {
            reason = "empty path";
            return false;
        }

        if (declared.Length > MaxRelativePathLength)
        {
            reason = $"path longer than {MaxRelativePathLength} characters";
            return false;
        }

        if (!string.Equals(declared, declared.Trim(), StringComparison.Ordinal))
        {
            reason = "leading or trailing whitespace";
            return false;
        }

        foreach (var ch in declared)
        {
            if (ch < 0x20 || ch == 0x7f)
            {
                reason = "control character";
                return false;
            }

            if (ch is '"' or '<' or '>' or '|' or '*' or '?' or ':')
            {
                reason = $"illegal character '{ch}'";
                return false;
            }
        }

        if (DriveLetterPattern.IsMatch(declared))
        {
            reason = "drive-letter path";
            return false;
        }

        if (declared[0] == '/' || declared[0] == '\\')
        {
            reason = "rooted or UNC path";
            return false;
        }

        var segments = declared.Split('/', '\\');
        var cleaned = new List<string>(segments.Length);
        foreach (var segment in segments)
        {
            if (segment.Length == 0)
            {
                reason = "empty path segment";
                return false;
            }

            if (segment == "." || segment == "..")
            {
                reason = $"'{segment}' path segment";
                return false;
            }

            if (segment.EndsWith('.') || segment.EndsWith(' '))
            {
                reason = "segment with trailing dot or space";
                return false;
            }

            var stem = segment;
            var dot = stem.IndexOf('.');
            if (dot >= 0)
                stem = stem.Substring(0, dot);

            if (ReservedDeviceNames.Contains(stem))
            {
                reason = "reserved device name '" + stem + "'";
                return false;
            }

            cleaned.Add(segment);
        }

        normalized = string.Join('/', cleaned);
        if (normalized.Length == 0)
        {
            reason = "empty path";
            return false;
        }

        return true;
    }

    private static string? ReadString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
            return null;

        return value.GetString();
    }

    private static string Describe(string value)
    {
        var shown = value.Length <= 72 ? value : value.Substring(0, 72) + "...";
        return string.Create(CultureInfo.InvariantCulture, $"'{shown}' (length {value.Length})");
    }
}
