using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Vendors.Abstractions;
using PlcMcp.Runtime.Governance;

namespace PlcMcp.Server.Governance;

/// <summary>
/// Canonical, injective payload encoder used for every engineering repair digest.
///
/// Every field is written as <c>name(u8=&lt;utf8-byte-length&gt;):&lt;value&gt;</c> and absent fields as
/// <c>name=#absent</c>. The explicit byte length means no field value can imitate a field boundary,
/// so two different field sets can never serialize to the same payload. This is what makes the
/// repair digests safe against separator shifting when vendor text reaches the hash.
/// </summary>
public static class EngineeringRepairCanonical
{
    /// <summary>Byte budget for a small binding/target digest input.</summary>
    public const int MaxBindingPayloadBytes = 16_384;

    /// <summary>Byte budget for hashing repair content (project/program/diff JSON).</summary>
    public const int MaxContentHashInputBytes = 4_194_304;

    /// <summary>
    /// The only encoder this module may use for digest bytes: no BOM, and illegal input throws.
    ///
    /// <see cref="Encoding.UTF8"/> is a <c>UTF8Encoding</c> with an <c>EncoderReplacementFallback</c>, so
    /// every unpaired surrogate encodes to the same three bytes <c>EF BF BD</c>. A digest taken over it is
    /// not injective: <c>"\uD800"</c> and <c>"\uDC00"</c> hash identically. Vendor-supplied repair text is
    /// attacker-influenced, so a collision here would let one hostile candidate carry the digest another
    /// candidate was approved for.
    /// </summary>
    public static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>True when <paramref name="value"/> holds a surrogate that is not part of a valid pair.</summary>
    public static bool HasUnpairedSurrogate(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                    return true;
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Rejects UTF-16 text that has no injective UTF-8 encoding, before it can reach any encoder or the
    /// JSON serializer's own escape path. Explicitly scanning is deliberate: it does not depend on whether
    /// a given runtime's <c>GetByteCount</c> validates, and it names the offending field.
    /// </summary>
    public static void RequireWellFormedUnicode(string? value, string context)
    {
        if (value is not null && HasUnpairedSurrogate(value))
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.InvalidUnicode,
                $"'{context}' contains an unpaired UTF-16 surrogate and therefore has no collision-free UTF-8 digest.");
    }

    /// <summary>Strict UTF-8 byte length of <paramref name="value"/>, rejecting unpaired surrogates.</summary>
    public static int Utf8ByteLength(string value, string context)
    {
        ArgumentNullException.ThrowIfNull(value);
        RequireWellFormedUnicode(value, context);
        return StrictUtf8.GetByteCount(value);
    }

    /// <summary>
    /// Serializes digest input with the repo's existing <c>EngineeringJson</c> convention and refuses text
    /// whose encoding already lost information.
    ///
    /// A lone surrogate inside an object graph never survives <c>JsonSerializer</c>: the default JavaScript
    /// encoder writes it as the escape text <c>\uFFFD</c>, so two different hostile graphs serialize to the
    /// same ASCII bytes and a strict encoder downstream would see nothing wrong. Scanning the serialized
    /// form is what closes that path. It also catches the double-escaped form inside <c>BeforeJson</c> and
    /// <c>AfterJson</c>, which are themselves JSON, so a surrogate collapsed by the inner serialization is
    /// still denied. Content holding a real U+FFFD is refused for the same reason — it is indistinguishable
    /// from a collapsed surrogate, and a digest must not rest on it.
    ///
    /// Only <c>EngineeringJson.Serialize</c> output needs this. Canonical-builder text is validated field by
    /// field instead, so ordinary text in a field value stays hashable.
    /// </summary>
    public static string SerializeForDigest(object value, string context)
    {
        ArgumentNullException.ThrowIfNull(value);
        string json = EngineeringJson.Serialize(value);
        if (json.Contains('\uFFFD') || json.Contains(ReplacementEscape, StringComparison.Ordinal))
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.InvalidUnicode,
                $"'{context}' serializes with a U+FFFD replacement character, so its digest would not be "
                + "collision-free. Repair content must be well-formed UTF-16 with no unpaired surrogates.");
        return json;
    }

    /// <summary>
    /// How <c>JsonSerializer</c> writes both a collapsed lone surrogate and a literal U+FFFD. Matching this
    /// text form also matches <c>\\\\uFFFD</c>, the form an inner JSON document leaves behind.
    /// </summary>
    public const string ReplacementEscape = "\\uFFFD";

    public sealed class Builder
    {
        private readonly StringBuilder _text = new();
        private readonly int _maxBytes;
        private int _bytes;
        private int _fields;

        public Builder(string domain, int maxBytes = MaxBindingPayloadBytes)
        {
            if (string.IsNullOrWhiteSpace(domain))
                throw new ArgumentException("A non-empty canonical domain is required.", nameof(domain));
            if (maxBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxBytes), "The canonical byte budget must be positive.");

            _maxBytes = maxBytes;
            // Written through Field() so the domain itself is length-prefixed and cannot be shifted.
            Field("domain", domain);
        }

        public Builder Field(string name, string? value)
        {
            RequireName(name);
            if (value is null)
            {
                Append(name, "=#absent");
            }
            else
            {
                int length = Utf8ByteLength(value, "canonical field '" + name + "'");
                Append(name, "(u8=" + length.ToString(CultureInfo.InvariantCulture) + "):");
                AppendRaw(value, length);
            }
            Separator();
            _fields++;
            return this;
        }

        public Builder Field(string name, int value)
            => Field(name, value.ToString(CultureInfo.InvariantCulture));

        public Builder Field(string name, bool value)
            => Field(name, value ? "true" : "false");

        public Builder Field(string name, DateTimeOffset value)
            => Field(name, value.ToString("O", CultureInfo.InvariantCulture));

        public string Build()
        {
            if (_fields < 2)
                throw new InvalidOperationException("At least one canonical field besides the domain is required.");
            return _text.ToString();
        }

        private void RequireName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("A canonical field name is required.", nameof(name));
            foreach (char forbidden in new[] { '(', '=', ':', ';' })
            {
                if (name.Contains(forbidden, StringComparison.Ordinal))
                    throw new ArgumentException(
                        $"A canonical field name must not contain '{forbidden}'.", nameof(name));
            }
        }

        private void Append(string name, string suffix)
        {
            // The length prefix must be the strict UTF-8 byte count, or the prefix stops describing the
            // bytes the digest is actually taken over.
            AppendRaw(name, Utf8ByteLength(name, "canonical field name"));
            AppendRaw(suffix, Utf8ByteLength(suffix, "canonical field separator"));
        }

        private void AppendRaw(string value, int utf8Bytes)
        {
            long total = (long)_bytes + utf8Bytes;
            if (total > _maxBytes)
                throw new EngineeringRepairApprovalBindingException(
                    EngineeringRepairApprovalCodes.CanonicalBudgetExceeded,
                    $"Canonical payload exceeds its {(_maxBytes).ToString(CultureInfo.InvariantCulture)}-byte budget.");
            _text.Append(value);
            _bytes = (int)total;
        }

        private void Separator()
        {
            AppendRaw(";", 1);
        }
    }
}

/// <summary>
/// Strict SHA-256 normalization and the single set of content hash definitions used by repair approvals.
/// All digests are 64 lowercase hexadecimal characters. Anything else is rejected, never coerced.
/// </summary>
public static class EngineeringRepairHashing
{
    public const int Sha256HexLength = 64;

    /// <summary>
    /// Lowercase-hex SHA-256 of strict UTF-8 bytes, matching EngineeringBuildRepairWorkflow's own hashing
    /// for every input that is valid UTF-16.
    ///
    /// Unpaired surrogates are refused rather than hashed: <see cref="Encoding.UTF8"/> would fold each one
    /// to <c>EF BF BD</c>, which is how two different hostile inputs end up with the same digest.
    /// </summary>
    public static string ComputeContentSha256(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        EngineeringRepairCanonical.RequireWellFormedUnicode(content, "hash input");
        long bytes = EngineeringRepairCanonical.Utf8ByteLength(content, "hash input");
        if (bytes is <= 0 or > MaxContentHashInputBytesLocal)
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.HashInputBudgetExceeded,
                $"Hash input must contain 1..{MaxContentHashInputBytesLocal} UTF-8 bytes.");
        return Lower(SHA256.HashData(EngineeringRepairCanonical.StrictUtf8.GetBytes(content)));
    }

    /// <summary>
    /// Normalizes a digest to 64 lowercase hex characters. Empty, short, long, non-hex or
    /// whitespace-padded input is rejected outright; a digest is never guessed or truncated.
    /// </summary>
    public static string NormalizeSha256(string? value, string fieldName)
    {
        ArgumentNullException.ThrowIfNull(fieldName);
        if (string.IsNullOrWhiteSpace(value))
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.InvalidDigestFormat, $"'{fieldName}' must be a non-empty SHA-256 hex digest.");
        if (value.Length != Sha256HexLength)
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.InvalidDigestFormat,
                $"'{fieldName}' must be exactly {Sha256HexLength} characters, got {value.Length.ToString(CultureInfo.InvariantCulture)}.");
        Span<char> buffer = stackalloc char[Sha256HexLength];
        for (int i = 0; i < Sha256HexLength; i++)
        {
            char c = value[i];
            if (char.IsUpper(c))
            {
                if (!Uri.IsHexDigit(c))
                    throw FormatError(fieldName);
                c = char.ToLowerInvariant(c);
            }
            else if (!Uri.IsHexDigit(c))
            {
                throw FormatError(fieldName);
            }
            buffer[i] = c;
        }
        return new string(buffer);
    }

    public static bool IsNormalizedSha256(string? value)
        => value is { Length: Sha256HexLength } && value.All(c => Uri.IsHexDigit(c) && !char.IsUpper(c));

    /// <summary>
    /// Project digest computed as SHA-256 of <c>EngineeringJson.Serialize(project)</c> — indented,
    /// camelCase, declaration-ordered JSON.
    ///
    /// This is NOT the same value as the persisted project artifact's <c>StoredEngineeringArtifact.Sha256</c>.
    /// The store writes the project through <c>SerializeCanonicalProject</c>, which re-sorts object keys
    /// ordinally and writes compact JSON, so hashing those bytes yields a different digest for the same
    /// project. When the artifact store is wired — which is the path
    /// <c>EngineeringBuildRepairWorkflow</c> takes, overwriting its local value with
    /// <c>snapshot.Artifact.Sha256</c> — an approval must commit to the persisted value, via
    /// <see cref="ComputePersistedProjectSha256"/> or by passing <c>snapshot.Artifact.Sha256</c> straight
    /// into <see cref="Create"/>. Using this function there produces a binding that cannot be
    /// cross-referenced against the job response.
    /// </summary>
    public static string ComputeProjectSha256(EngineeringProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return ComputeContentSha256(
            EngineeringRepairCanonical.SerializeForDigest(project, nameof(EngineeringProject)));
    }

    /// <summary>
    /// Project digest the artifact store actually persists, i.e. the value of
    /// <c>StoredEngineeringProjectSnapshot.Artifact.Sha256</c>: SHA-256 over the stored canonical bytes
    /// (ordinal-sorted keys, compact JSON). Use this for the binding's <c>sourceProjectSha256</c> whenever
    /// the repair runs against a stored project, so approval, evidence record and job response agree.
    /// </summary>
    public static string ComputePersistedProjectSha256(byte[] storedProjectJson)
    {
        ArgumentNullException.ThrowIfNull(storedProjectJson);
        if (storedProjectJson.Length is 0 or > MaxContentHashInputBytesLocal)
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.HashInputBudgetExceeded,
                $"Persisted project bytes must be 1..{MaxContentHashInputBytesLocal} in length.");
        return Convert.ToHexString(SHA256.HashData(storedProjectJson)).ToLowerInvariant();
    }

    /// <summary>
    /// Canonical Ladder IR digest. Deliberately the same computation as
    /// <c>EngineeringBuildRepairWorkflow</c>'s <c>sourceProgramSha256</c>/<c>resultProgramSha256</c>,
    /// so an approved binding and a persisted job response agree byte for byte.
    /// </summary>
    public static string ComputeProgramSha256(LadderProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        return ComputeContentSha256(
            EngineeringRepairCanonical.SerializeForDigest(program, nameof(LadderProgram)));
    }

    /// <summary>Domain tag for the reviewed-diff digest, in the repo's existing digest-scheme style.</summary>
    public const string DiffDigestScheme = "engineering-repair-diff-v1";

    /// <summary>
    /// Reviewed-content digest for one repair diff, serialized with the repo's existing
    /// <c>EngineeringJson.Serialize</c> convention (same shape as <c>AutoShopWriteRegister</c>'s
    /// operation digest), so it cannot drift from the source-hash style already used in the workflow.
    ///
    /// Scope is the reviewed content only: round, summary, semantic flag, before/after snapshots,
    /// diff text and whether approval was required. <c>Applied</c> and <c>ValidationPassed</c> are
    /// deliberately EXCLUDED: <c>BuildRepairAgent</c> hands the approve delegate a diff with
    /// <c>Applied=false</c> and later stores the same diff in <see cref="BuildRepairResult.Diffs"/>
    /// with <c>Applied=true</c>, so either flag would move the digest after approval and break the
    /// binding. A re-labelled round, an edited summary, a flipped semantic flag or a swapped snapshot
    /// still changes the digest.
    /// </summary>
    public static string ComputeDiffSha256(BuildRepairDiff diff)
    {
        ArgumentNullException.ThrowIfNull(diff);
        string canonical = EngineeringRepairCanonical.SerializeForDigest(new
        {
            scheme = DiffDigestScheme,
            repairRound = diff.RepairRound,
            summary = diff.Summary,
            isSemanticChange = diff.IsSemanticChange,
            beforeJson = diff.BeforeJson,
            afterJson = diff.AfterJson,
            diffText = diff.DiffText,
            approvalRequired = diff.ApprovalRequired,
        }, nameof(BuildRepairDiff));
        return ComputeContentSha256(canonical);
    }

    /// <summary>Domain tag for a per-lifecycle-state diff record identity. Not an approval digest.</summary>
    public const string DiffRecordScheme = "engineering-repair-diff-record-v1";

    /// <summary>
    /// Artifact-identity digest: the reviewed-content digest of <see cref="ComputeDiffSha256"/> plus the
    /// lifecycle state (<c>Applied</c>, <c>ValidationPassed</c>).
    ///
    /// This exists so a content-addressed diff store can keep "reviewed" and "applied" snapshots as two
    /// distinct records without polluting the approval binding. NEVER feed this into
    /// <see cref="EngineeringRepairApprovalBinding"/>: because <c>BuildRepairAgent</c> flips
    /// <c>Applied</c> to true after the approve delegate returns, a binding keyed on this digest would
    /// invalidate itself between approval and persistence. Approval binding uses
    /// <see cref="ComputeDiffSha256"/>; record identity uses this.
    /// </summary>
    public static string ComputeDiffRecordSha256(BuildRepairDiff diff)
    {
        ArgumentNullException.ThrowIfNull(diff);
        string canonical = EngineeringRepairCanonical.SerializeForDigest(new
        {
            scheme = DiffRecordScheme,
            diffSha256 = ComputeDiffSha256(diff),
            applied = diff.Applied,
            validationPassed = diff.ValidationPassed,
        }, nameof(BuildRepairDiff) + ".record");
        return ComputeContentSha256(canonical);
    }

    private const int MaxContentHashInputBytesLocal = EngineeringRepairCanonical.MaxContentHashInputBytes;

    private static string Lower(byte[] hash) => Convert.ToHexString(hash).ToLowerInvariant();

    private static EngineeringRepairApprovalBindingException FormatError(string fieldName)
        => new(EngineeringRepairApprovalCodes.InvalidDigestFormat,
            $"'{fieldName}' must contain only hexadecimal characters.");
}

/// <summary>Stable machine-readable reasons. Root integration and audit records key on these codes.</summary>
public static class EngineeringRepairApprovalCodes
{
    public const string Authorized = "A_REPAIR_APPROVAL_BOUND";

    // Binding / digest construction.
    public const string InvalidDigestFormat = "E_REPAIR_DIGEST_FORMAT";
    public const string HashInputBudgetExceeded = "E_REPAIR_HASH_INPUT_BUDGET";
    public const string CanonicalBudgetExceeded = "E_REPAIR_CANONICAL_BUDGET";
    public const string InvalidUnicode = "E_REPAIR_INVALID_UNICODE";
    public const string InvalidIdentifier = "E_REPAIR_IDENTIFIER_FORMAT";
    public const string InvalidTarget = "E_REPAIR_TARGET_FORMAT";
    public const string InvalidRound = "E_REPAIR_ROUND_INVALID";
    public const string InvalidLifetime = "E_REPAIR_LIFETIME_INVALID";

    // Binding-to-reality comparison.
    public const string BindingMissing = "E_REPAIR_BINDING_MISSING";
    public const string FactsMissing = "E_REPAIR_FACTS_MISSING";
    public const string ProjectMismatch = "E_REPAIR_PROJECT_MISMATCH";
    public const string TargetMismatch = "E_REPAIR_TARGET_MISMATCH";
    public const string SourceProjectHashMismatch = "E_REPAIR_SOURCE_PROJECT_HASH_MISMATCH";
    public const string SourceProgramHashMismatch = "E_REPAIR_SOURCE_PROGRAM_HASH_MISMATCH";
    public const string CandidateHashMismatch = "E_REPAIR_CANDIDATE_HASH_MISMATCH";
    public const string DiffHashMismatch = "E_REPAIR_DIFF_HASH_MISMATCH";
    public const string RoundMismatch = "E_REPAIR_ROUND_MISMATCH";
    public const string RoundCeilingMismatch = "E_REPAIR_ROUND_CEILING_MISMATCH";
    public const string BindingExpired = "E_REPAIR_BINDING_EXPIRED";
    public const string BindingNotYetValid = "E_REPAIR_BINDING_NOT_YET_VALID";
    public const string ReviewerSelfMinted = "E_REPAIR_REVIEWER_SELF_MINTED";

    // External approval comparison / delegation.
    public const string ApprovalMissing = "E_REPAIR_APPROVAL_MISSING";
    public const string ApprovalActionMismatch = "E_REPAIR_APPROVAL_ACTION_MISMATCH";
    public const string ApprovalTargetMismatch = "E_REPAIR_APPROVAL_TARGET_MISMATCH";
    public const string ApprovalDigestMismatch = "E_REPAIR_APPROVAL_DIGEST_MISMATCH";
    public const string ApprovalIdMismatch = "E_REPAIR_APPROVAL_ID_MISMATCH";
    public const string ApprovalReviewerMismatch = "E_REPAIR_APPROVAL_REVIEWER_MISMATCH";
    public const string ApprovalWindowMismatch = "E_REPAIR_APPROVAL_WINDOW_MISMATCH";
    public const string ApprovalMetadataMissing = "E_REPAIR_APPROVAL_METADATA_MISSING";
    public const string ApprovalMetadataKeyRejected = "E_REPAIR_APPROVAL_METADATA_KEY_REJECTED";
    public const string ApprovalClientAuthorized = "E_REPAIR_APPROVAL_CLIENT_AUTHORIZED";
    public const string ApprovalVerifierRejected = "E_REPAIR_APPROVAL_VERIFIER_REJECTED";
    public const string ApprovalVerifierUnavailable = "E_REPAIR_APPROVAL_VERIFIER_UNAVAILABLE";
    public const string ApprovalNotPhysical = "E_REPAIR_APPROVAL_NOT_PHYSICAL";
    public const string ApprovalIntegrityOnly = "E_REPAIR_APPROVAL_INTEGRITY_ONLY";
    public const string ApprovalReplayed = "E_REPAIR_APPROVAL_REPLAYED";
}

/// <summary>
/// Immutable, exact-CPU/IDE target identity for a repair approval.
///
/// Validation mirrors <c>EngineeringBuildRepairWorkflow.ValidateTarget</c> so an approvable target is
/// exactly the set of targets the offline workflow can execute. Nothing is inferred or defaulted: a
/// different runtime version is a different fingerprint.
/// </summary>
public sealed record EngineeringRepairTargetFingerprint
{
    public const int MaxComponentChars = 128;
    public const string CanonicalDomain = "plc-mcp:engineering-repair-target:v1";

    private EngineeringRepairTargetFingerprint(
        PlcVendor vendor, string productLine, string cpuModel, string ideName, string ideVersion, string? runtimeVersion)
    {
        Vendor = vendor;
        ProductLine = productLine;
        CpuModel = cpuModel;
        IdeName = ideName;
        IdeVersion = ideVersion;
        RuntimeVersion = runtimeVersion;

        Canonical = new EngineeringRepairCanonical.Builder(CanonicalDomain)
            .Field("vendor", vendor.ToString())
            .Field("productLine", productLine)
            .Field("cpuModel", cpuModel)
            .Field("ideName", ideName)
            .Field("ideVersion", ideVersion)
            .Field("runtimeVersion", runtimeVersion)
            .Build();
        TargetSha256 = EngineeringRepairHashing.ComputeContentSha256(Canonical);
    }

    public PlcVendor Vendor { get; }
    public string ProductLine { get; }
    public string CpuModel { get; }
    public string IdeName { get; }
    public string IdeVersion { get; }
    public string? RuntimeVersion { get; }

    /// <summary>Injective canonical target text. Used as <see cref="ApprovalBinding.TargetId"/>.</summary>
    public string Canonical { get; }

    /// <summary>SHA-256 of <see cref="Canonical"/>; carried in approval metadata as <c>target_serial</c>.</summary>
    public string TargetSha256 { get; }

    public static EngineeringRepairTargetFingerprint Create(
        PlcVendor vendor,
        string productLine,
        string cpuModel,
        string ideName,
        string ideVersion,
        string? runtimeVersion = null)
    {
        if (!Enum.IsDefined(vendor))
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.InvalidTarget, "A defined vendor is required for a repair approval target.");

        return new EngineeringRepairTargetFingerprint(
            vendor,
            Validate(productLine, nameof(productLine)),
            Validate(cpuModel, nameof(cpuModel)),
            Validate(ideName, nameof(ideName)),
            Validate(ideVersion, nameof(ideVersion)),
            runtimeVersion is null ? null : Validate(runtimeVersion, nameof(runtimeVersion)));
    }

    public static EngineeringRepairTargetFingerprint From(EngineeringTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Create(target.Vendor, target.ProductLine, target.CpuModel, target.IdeName, target.IdeVersion, target.RuntimeVersion);
    }

    public EngineeringTarget ToTarget() => new(Vendor, ProductLine, CpuModel, IdeName, IdeVersion, RuntimeVersion);

    private static string Validate(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxComponentChars || value.Any(char.IsControl))
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.InvalidTarget,
                $"'{name}' must be 1..{MaxComponentChars} characters without control characters.");
        return value;
    }
}

/// <summary>
/// The immutable hash binding for one approved semantic repair round (architecture §9 repair approval binding).
///
/// The binding is content addressed by <see cref="BindingSha256"/>, which covers the project, the exact
/// target fingerprint, the source project digest, the source program digest, the candidate program digest,
/// the diff digest, the repair round and the round ceiling, plus the approval identity and validity window.
/// That digest is what the human signature commits to: an approval for candidate A cannot be replayed
/// against candidate B, another target, another round or another expiry, because any of those changes
/// produces a different digest.
/// </summary>
public sealed record EngineeringRepairApprovalBinding
{
    public const string SchemaVersion = "1.0";
    public const string CanonicalDomain = "plc-mcp:engineering-repair-approval-binding:v1";

    /// <summary>
    /// Fixed approval action kind. Never taken from a request, so an approval minted for some other
    /// engineering action cannot authorize a repair, and an approval cannot widen itself.
    /// </summary>
    public const string ApprovalActionKind = "EngineeringBuildRepair";

    /// <summary>Hard round ceiling, pinned to the same constant BuildRepairAgent enforces.</summary>
    public const int MaxRepairRoundsCeiling = BuildRepairAgentOptions.MaximumAllowedRepairRounds;

    /// <summary>An approval may not outlive this window; long-lived blank checks are refused.</summary>
    public static readonly TimeSpan MaxApprovalLifetime = TimeSpan.FromHours(24);

    public const int MaxProjectIdChars = 128;
    public const int MaxApprovalIdChars = 128;
    public const int MaxReviewerChars = 256;

    /// <summary>Values longer than this normalize on the heap. It changes nothing about detection.</summary>
    private const int MaxIdentityStackChars = 1_024;

    private EngineeringRepairApprovalBinding(
        string projectId,
        EngineeringRepairTargetFingerprint target,
        string sourceProjectSha256,
        string sourceProgramSha256,
        string candidateProgramSha256,
        string diffSha256,
        int repairRound,
        int maxRepairRounds,
        string approvalId,
        string reviewer,
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt)
    {
        ProjectId = projectId;
        Target = target;
        SourceProjectSha256 = sourceProjectSha256;
        SourceProgramSha256 = sourceProgramSha256;
        CandidateProgramSha256 = candidateProgramSha256;
        DiffSha256 = diffSha256;
        RepairRound = repairRound;
        MaxRepairRounds = maxRepairRounds;
        ApprovalId = approvalId;
        Reviewer = reviewer;
        IssuedAt = issuedAt;
        ExpiresAt = expiresAt;

        CanonicalPayload = new EngineeringRepairCanonical.Builder(CanonicalDomain)
            .Field("schemaVersion", SchemaVersion)
            .Field("projectId", projectId)
            .Field("target", target.Canonical)
            .Field("sourceProjectSha256", sourceProjectSha256)
            .Field("sourceProgramSha256", sourceProgramSha256)
            .Field("candidateProgramSha256", candidateProgramSha256)
            .Field("diffSha256", diffSha256)
            .Field("repairRound", repairRound)
            .Field("maxRepairRounds", maxRepairRounds)
            .Field("approvalId", approvalId)
            .Field("reviewer", reviewer)
            .Field("issuedAt", issuedAt)
            .Field("expiresAt", expiresAt)
            .Build();
        BindingSha256 = EngineeringRepairHashing.ComputeContentSha256(CanonicalPayload);
    }

    public string ProjectId { get; }
    public EngineeringRepairTargetFingerprint Target { get; }
    public string SourceProjectSha256 { get; }
    public string SourceProgramSha256 { get; }
    public string CandidateProgramSha256 { get; }
    public string DiffSha256 { get; }
    public int RepairRound { get; }
    public int MaxRepairRounds { get; }
    public string ApprovalId { get; }
    public string Reviewer { get; }
    public DateTimeOffset IssuedAt { get; }
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>Injective canonical text behind <see cref="BindingSha256"/>; safe to journal for audit.</summary>
    public string CanonicalPayload { get; }

    /// <summary>Content address of this binding. Carried as <see cref="ApprovalBinding.ProjectHash"/>.</summary>
    public string BindingSha256 { get; }

    /// <summary>Approval validity window in whole seconds, remaining at evaluation time.</summary>
    public TimeSpan Lifetime => ExpiresAt - IssuedAt;

    public static EngineeringRepairApprovalBinding Create(
        string projectId,
        EngineeringRepairTargetFingerprint target,
        string sourceProjectSha256,
        string sourceProgramSha256,
        string candidateProgramSha256,
        string diffSha256,
        int repairRound,
        int maxRepairRounds,
        string approvalId,
        string reviewer,
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new EngineeringRepairApprovalBinding(
            ValidateText(projectId, MaxProjectIdChars, EngineeringRepairApprovalCodes.InvalidIdentifier, nameof(projectId)),
            target,
            EngineeringRepairHashing.NormalizeSha256(sourceProjectSha256, nameof(sourceProjectSha256)),
            EngineeringRepairHashing.NormalizeSha256(sourceProgramSha256, nameof(sourceProgramSha256)),
            EngineeringRepairHashing.NormalizeSha256(candidateProgramSha256, nameof(candidateProgramSha256)),
            EngineeringRepairHashing.NormalizeSha256(diffSha256, nameof(diffSha256)),
            ValidateRound(repairRound, maxRepairRounds),
            maxRepairRounds,
            ValidateText(approvalId, MaxApprovalIdChars, EngineeringRepairApprovalCodes.InvalidIdentifier, nameof(approvalId)),
            ValidateReviewer(reviewer),
            ValidateWindow(issuedAt, expiresAt),
            expiresAt);
    }

    /// <summary>
    /// Convenience construction that computes every digest from the real objects, so callers never
    /// hand-transcribe a hash. Program and diff digests match the workflow exactly.
    ///
    /// <paramref name="persistedProjectSha256"/> must be supplied whenever the repair runs against a
    /// stored project: pass <c>snapshot.Artifact.Sha256</c> (or
    /// <see cref="EngineeringRepairHashing.ComputePersistedProjectSha256"/>(snapshot.Content)). Leaving it
    /// null falls back to <see cref="EngineeringRepairHashing.ComputeProjectSha256"/>, which is the
    /// un-persisted in-memory shape and does NOT equal the stored artifact hash.
    /// </summary>
    public static EngineeringRepairApprovalBinding CreateForRepair(
        EngineeringProject project,
        LadderProgram sourceProgram,
        LadderProgram candidateProgram,
        BuildRepairDiff diff,
        EngineeringTarget target,
        int maxRepairRounds,
        string approvalId,
        string reviewer,
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt,
        string? persistedProjectSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(sourceProgram);
        ArgumentNullException.ThrowIfNull(candidateProgram);
        ArgumentNullException.ThrowIfNull(diff);
        ArgumentNullException.ThrowIfNull(target);
        if (diff.RepairRound > maxRepairRounds)
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.InvalidRound,
                "The diff repair round exceeds the approved round ceiling.");

        return Create(
            ValidateText(project.ProjectId, MaxProjectIdChars, EngineeringRepairApprovalCodes.InvalidIdentifier, nameof(project)),
            EngineeringRepairTargetFingerprint.From(target),
            persistedProjectSha256 ?? EngineeringRepairHashing.ComputeProjectSha256(project),
            EngineeringRepairHashing.ComputeProgramSha256(sourceProgram),
            EngineeringRepairHashing.ComputeProgramSha256(candidateProgram),
            EngineeringRepairHashing.ComputeDiffSha256(diff),
            diff.RepairRound,
            maxRepairRounds,
            approvalId,
            reviewer,
            issuedAt,
            expiresAt);
    }

    /// <summary>
    /// The only caller-supplied metadata keys the projection accepts. <c>idp_token</c> and <c>is_human</c>
    /// are read by the shipped <see cref="ExternalHumanAttestationValidator"/>, <c>source</c> by
    /// <see cref="ApprovalBindingVerifier"/>, and <c>issuer</c>/<c>claims</c> are the host attestation
    /// callback convention already used in JobApprovalHardeningTests. The projection is therefore a
    /// closed set of fields and cannot be used to smuggle custom claims into an approval.
    /// </summary>
    public static readonly IReadOnlySet<string> PermittedIdentityClaimKeys =
        new HashSet<string>(StringComparer.Ordinal) { "idp_token", "issuer", "claims", "is_human", "source" };

    /// <summary>
    /// Projects this binding into the existing <see cref="ApprovalBinding"/> shape that
    /// <see cref="IApprovalBindingVerifier"/> consumes. Metadata is a closed set: the module's own
    /// fixed keys, plus only <see cref="PermittedIdentityClaimKeys"/>. This is a to-be-signed
    /// projection, not an authorization: the signature and the human attestation must come from the
    /// external identity provider, and <see cref="EngineeringRepairApprovalBindingVerifier"/> still
    /// requires an externally produced approval object before it authorizes anything.
    /// </summary>
    public ApprovalBinding ToApprovalBindingProjection(
        string nonce,
        string signature = "",
        IReadOnlyDictionary<string, string>? identityClaims = null)
    {
        ValidateText(nonce, MaxApprovalIdChars, EngineeringRepairApprovalCodes.InvalidIdentifier, nameof(nonce));
        // Both land in the existing verifier's own canonical payload, which this module does not control,
        // so a colliding encoding must not be handed to it.
        EngineeringRepairCanonical.RequireWellFormedUnicode(signature, nameof(signature));

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (identityClaims is not null)
        {
            foreach (KeyValuePair<string, string> claim in identityClaims)
            {
                if (!PermittedIdentityClaimKeys.Contains(claim.Key))
                    throw new EngineeringRepairApprovalBindingException(
                        EngineeringRepairApprovalCodes.ApprovalMetadataKeyRejected,
                        $"Metadata key '{claim.Key}' is not permitted; the projection accepts a closed set of attestation keys only.");
                EngineeringRepairCanonical.RequireWellFormedUnicode(claim.Value, "metadata '" + claim.Key + "'");
                metadata[claim.Key] = claim.Value;
            }
        }

        // Signature-covered slots of the existing canonical payload.
        metadata["target_serial"] = Target.TargetSha256;
        metadata["nonce"] = nonce;
        // Advisory audit claims. Written last so a caller cannot spoof them.
        metadata["approval_channel"] = "external_idp";
        metadata["repair_schema_version"] = SchemaVersion;
        metadata["repair_binding_sha256"] = BindingSha256;
        metadata["repair_project_id"] = ProjectId;
        metadata["repair_source_project_sha256"] = SourceProjectSha256;
        metadata["repair_source_program_sha256"] = SourceProgramSha256;
        metadata["repair_candidate_program_sha256"] = CandidateProgramSha256;
        metadata["repair_diff_sha256"] = DiffSha256;
        metadata["repair_round"] = RepairRound.ToString(CultureInfo.InvariantCulture);
        metadata["repair_max_rounds"] = MaxRepairRounds.ToString(CultureInfo.InvariantCulture);
        metadata["offline_only"] = "true";
        metadata["is_vendor_native_evidence"] = "false";

        return new ApprovalBinding(
            ApprovalId: ApprovalId,
            TargetId: Target.Canonical,
            ActionKind: ApprovalActionKind,
            ProjectHash: BindingSha256,
            ApprovedBy: Reviewer,
            IssuedAt: IssuedAt,
            ExpiresAt: ExpiresAt,
            Signature: signature,
            Reason: $"Approved semantic repair round {RepairRound.ToString(CultureInfo.InvariantCulture)} of {MaxRepairRounds.ToString(CultureInfo.InvariantCulture)} for project {ProjectId}.",
            Metadata: metadata);
    }

    /// <summary>True when this binding's window covers <paramref name="asOfUtc"/>.</summary>
    public bool IsWithinValidityWindow(DateTimeOffset asOfUtc) => IssuedAt <= asOfUtc && ExpiresAt > asOfUtc;

    private static int ValidateRound(int repairRound, int maxRepairRounds)
    {
        if (maxRepairRounds is < 1 or > MaxRepairRoundsCeiling)
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.InvalidRound,
                $"maxRepairRounds must be within 1..{MaxRepairRoundsCeiling.ToString(CultureInfo.InvariantCulture)} repair rounds.");
        if (repairRound < 1 || repairRound > maxRepairRounds)
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.InvalidRound,
                $"RepairRound must be within 1..{maxRepairRounds.ToString(CultureInfo.InvariantCulture)}.");
        return repairRound;
    }

    private static DateTimeOffset ValidateWindow(DateTimeOffset issuedAt, DateTimeOffset expiresAt)
    {
        if (expiresAt <= issuedAt)
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.InvalidLifetime, "ExpiresAt must be later than IssuedAt.");
        if (expiresAt - issuedAt > MaxApprovalLifetime)
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.InvalidLifetime,
                $"A repair approval lifetime must not exceed {MaxApprovalLifetime.TotalHours.ToString(CultureInfo.InvariantCulture)} hours.");
        return issuedAt;
    }

    private static string ValidateReviewer(string reviewer)
    {
        string validated = ValidateText(reviewer, MaxReviewerChars, EngineeringRepairApprovalCodes.InvalidIdentifier, nameof(reviewer));
        if (IsNonHumanIdentity(validated))
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.ReviewerSelfMinted,
                "A self-minted, local or automated identity cannot be recorded as the human repair reviewer.");
        return validated;
    }

    /// <summary>Identity markers that prove nothing about a human approver.</summary>
    internal static bool IsNonHumanIdentity(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        // Separator removal and case folding are applied to the whole value, so padding cannot hide a
        // marker by pushing it past a scan limit. Stack use stays bounded: longer values normalize on
        // the heap instead.
        Span<char> buffer = value.Length <= MaxIdentityStackChars
            ? stackalloc char[value.Length]
            : new char[value.Length];
        int length = 0;
        foreach (char character in value)
        {
            if (character is '-' or '_' or ' ')
                continue;
            buffer[length++] = char.ToLowerInvariant(character);
        }

        string normalized = new(buffer[..length]);
        return normalized.Length == 0 || normalized is "self"
            or "selfminted"
            or "selfapproved"
            or "local"
            or "localhost"
            or "system"
            or "auto"
            or "automatic"
            or "anonymous"
            or "client"
            or "clientbool"
            or "bool"
            or "true"
            or "mcpclient"
            or "caller"
            or "agent"
            or "ai"
            or "model"
            or "llm"
            or "pipeline"
            or "plcruntimeservice";
    }

    private static string ValidateText(string? value, int maxChars, string code, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxChars || value.Any(char.IsControl))
            throw new EngineeringRepairApprovalBindingException(
                code, $"'{name}' must be 1..{maxChars.ToString(CultureInfo.InvariantCulture)} characters without control characters.");
        // Checked after the shape rules so a hostile encoding is reported as itself, not as a length fault.
        EngineeringRepairCanonical.RequireWellFormedUnicode(value, name);
        return value;
    }
}

/// <summary>
/// What the repair actually is at execution time. Produced from the live project, program, candidate,
/// diff and target, then compared field by field against the approved binding.
/// </summary>
public sealed record EngineeringRepairApprovalFacts
{
    private EngineeringRepairApprovalFacts(
        string projectId,
        EngineeringRepairTargetFingerprint target,
        string sourceProjectSha256,
        string sourceProgramSha256,
        string candidateProgramSha256,
        string diffSha256,
        int repairRound,
        int maxRepairRounds)
    {
        ProjectId = projectId;
        Target = target;
        SourceProjectSha256 = sourceProjectSha256;
        SourceProgramSha256 = sourceProgramSha256;
        CandidateProgramSha256 = candidateProgramSha256;
        DiffSha256 = diffSha256;
        RepairRound = repairRound;
        MaxRepairRounds = maxRepairRounds;
    }

    public string ProjectId { get; }
    public EngineeringRepairTargetFingerprint Target { get; }
    public string SourceProjectSha256 { get; }
    public string SourceProgramSha256 { get; }
    public string CandidateProgramSha256 { get; }
    public string DiffSha256 { get; }
    public int RepairRound { get; }
    public int MaxRepairRounds { get; }

    public static EngineeringRepairApprovalFacts Create(
        string projectId,
        EngineeringRepairTargetFingerprint target,
        string sourceProjectSha256,
        string sourceProgramSha256,
        string candidateProgramSha256,
        string diffSha256,
        int repairRound,
        int maxRepairRounds)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (string.IsNullOrWhiteSpace(projectId) || projectId.Length > EngineeringRepairApprovalBinding.MaxProjectIdChars
            || projectId.Any(char.IsControl))
            throw new EngineeringRepairApprovalBindingException(
                EngineeringRepairApprovalCodes.InvalidIdentifier, "A bounded non-empty project id is required.");

        return new EngineeringRepairApprovalFacts(
            projectId,
            target,
            EngineeringRepairHashing.NormalizeSha256(sourceProjectSha256, nameof(sourceProjectSha256)),
            EngineeringRepairHashing.NormalizeSha256(sourceProgramSha256, nameof(sourceProgramSha256)),
            EngineeringRepairHashing.NormalizeSha256(candidateProgramSha256, nameof(candidateProgramSha256)),
            EngineeringRepairHashing.NormalizeSha256(diffSha256, nameof(diffSha256)),
            repairRound,
            maxRepairRounds);
    }

    /// <summary>
    /// Derives a variant through the same validating factory. Deliberately not a <c>with</c> clone: an
    /// observed drift must still pass digest and identifier normalization to exist at all.
    /// </summary>
    public EngineeringRepairApprovalFacts With(
        string? projectId = null,
        EngineeringRepairTargetFingerprint? target = null,
        string? sourceProjectSha256 = null,
        string? sourceProgramSha256 = null,
        string? candidateProgramSha256 = null,
        string? diffSha256 = null,
        int? repairRound = null,
        int? maxRepairRounds = null)
        => Create(
            projectId ?? ProjectId,
            target ?? Target,
            sourceProjectSha256 ?? SourceProjectSha256,
            sourceProgramSha256 ?? SourceProgramSha256,
            candidateProgramSha256 ?? CandidateProgramSha256,
            diffSha256 ?? DiffSha256,
            repairRound ?? RepairRound,
            maxRepairRounds ?? MaxRepairRounds);

    /// <summary>
    /// Computes the facts from the live objects. Pass <c>snapshot.Artifact.Sha256</c> as
    /// <paramref name="persistedProjectSha256"/> when the repair runs against a stored project, mirroring
    /// <see cref="EngineeringRepairApprovalBinding.CreateForRepair"/>; otherwise the observed source
    /// project digest will not match the approved one and every evaluation denies.
    /// </summary>
    public static EngineeringRepairApprovalFacts Observe(
        EngineeringProject project,
        LadderProgram sourceProgram,
        LadderProgram candidateProgram,
        BuildRepairDiff diff,
        EngineeringTarget target,
        int maxRepairRounds,
        string? persistedProjectSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(sourceProgram);
        ArgumentNullException.ThrowIfNull(candidateProgram);
        ArgumentNullException.ThrowIfNull(diff);
        ArgumentNullException.ThrowIfNull(target);
        return Create(
            project.ProjectId,
            EngineeringRepairTargetFingerprint.From(target),
            persistedProjectSha256 ?? EngineeringRepairHashing.ComputeProjectSha256(project),
            EngineeringRepairHashing.ComputeProgramSha256(sourceProgram),
            EngineeringRepairHashing.ComputeProgramSha256(candidateProgram),
            EngineeringRepairHashing.ComputeDiffSha256(diff),
            diff.RepairRound,
            maxRepairRounds);
    }
}

/// <summary>
/// Outcome of one repair-approval evaluation.
///
/// <see cref="IsNativeVerifiedEvidence"/>, <see cref="PhysicalActionPermitted"/> and
/// <see cref="VendorCompileEvidence"/> are read-only constants, not settable members, so no code path —
/// including object initializers and <c>with</c> expressions — can turn a repair approval into evidence
/// that a vendor compile happened, that a native artifact exists, or that a physical action is allowed.
/// </summary>
public sealed record EngineeringRepairApprovalDecision
{
    /// <summary>Standing evidence boundary quoted with every decision.</summary>
    public const string EvidenceBoundary =
        "A bound repair approval proves only that an external human identity committed to these exact digests for this target and round. " +
        "It is not vendor-native evidence, not proof of a vendor compiler run, and never authorizes download, RUN/STOP or Force.";

    private EngineeringRepairApprovalDecision(
        bool isAuthorized,
        string reasonCode,
        string message,
        bool consumed,
        string bindingSha256,
        string? approvalId,
        string? reviewer,
        string? targetFingerprintSha256,
        int repairRound,
        DateTimeOffset evaluatedAt,
        DateTimeOffset expiresAt,
        IReadOnlyList<string> findings,
        string? providerName)
    {
        IsAuthorized = isAuthorized;
        ReasonCode = reasonCode;
        Message = message;
        Consumed = consumed;
        BindingSha256 = bindingSha256;
        ApprovalId = approvalId;
        Reviewer = reviewer;
        TargetFingerprintSha256 = targetFingerprintSha256;
        RepairRound = repairRound;
        EvaluatedAt = evaluatedAt;
        ExpiresAt = expiresAt;
        Findings = findings;
        ProviderName = providerName;
    }

    public bool IsAuthorized { get; }
    public string ReasonCode { get; }
    public string Message { get; }

    /// <summary>True only when the external approval was verified and consumed exactly once.</summary>
    public bool Consumed { get; }
    public string BindingSha256 { get; }
    public string? ApprovalId { get; }
    public string? Reviewer { get; }
    public string? TargetFingerprintSha256 { get; }
    public int RepairRound { get; }
    public DateTimeOffset EvaluatedAt { get; }
    public DateTimeOffset ExpiresAt { get; }
    public IReadOnlyList<string> Findings { get; }
    public string? ProviderName { get; }

    public bool IsNativeVerifiedEvidence => false;
    public bool VendorCompileEvidence => false;
    public bool PhysicalActionPermitted => false;
    public bool AuthorizesDownloadOrRunStop => false;

    /// <summary>
    /// The evidence ceiling as machine-readable flags. <c>nativeVerifiedEvidence</c> is always false and
    /// <c>evidenceBoundary</c> is always present so a report cannot drop the disclaimer.
    /// </summary>
    public IReadOnlyDictionary<string, string> EvidenceFlags => SharedEvidenceFlags;

    private static readonly IReadOnlyDictionary<string, string> SharedEvidenceFlags =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["nativeVerifiedEvidence"] = "false",
            ["vendorCompileExecuted"] = "false",
            ["physicalActionPermitted"] = "false",
            ["offlineOnly"] = "true",
            ["evidenceBoundary"] = EvidenceBoundary,
        };

    internal static EngineeringRepairApprovalDecision Deny(
        string code, string message, EngineeringRepairApprovalBinding? binding, DateTimeOffset evaluatedAt, IReadOnlyList<string>? findings = null)
        => new(false, code, message, false,
            binding?.BindingSha256 ?? string.Empty, binding?.ApprovalId, binding?.Reviewer,
            binding?.Target.TargetSha256, binding?.RepairRound ?? 0, evaluatedAt,
            binding?.ExpiresAt ?? DateTimeOffset.MinValue, findings ?? Array.Empty<string>(), null);

    internal static EngineeringRepairApprovalDecision Grant(
        EngineeringRepairApprovalBinding binding, DateTimeOffset evaluatedAt, string providerName, IReadOnlyList<string> findings)
        => new(true, EngineeringRepairApprovalCodes.Authorized,
            $"Repair approval bound and consumed against digest {binding.BindingSha256} for round {binding.RepairRound.ToString(CultureInfo.InvariantCulture)} of {binding.MaxRepairRounds.ToString(CultureInfo.InvariantCulture)}.",
            true, binding.BindingSha256, binding.ApprovalId, binding.Reviewer, binding.Target.TargetSha256,
            binding.RepairRound, evaluatedAt, binding.ExpiresAt, findings, providerName);
}

/// <summary>
/// Adapter that turns the existing runtime approval machinery into repair-round authorization
/// (architecture §9). It does not implement, replace or bypass signature, attestation or replay logic:
/// every authorization still runs through <see cref="IApprovalBindingVerifier.VerifyAndConsumeAsync"/>.
///
/// Posture:
/// <list type="bullet">
/// <item>A repair approval is bound to one (project, target, source project, source program, candidate,
/// diff, round) tuple. Any change to any digest, the target, the round or the validity window denies.</item>
/// <item>There is no boolean or self-minted input anywhere in the API. A caller cannot assert that a
/// repair is approved; only an externally signed, human-attested, once-consumed approval can.</item>
/// <item>An integrity-only or non-consuming result never authorizes, and a grant still reports
/// <see cref="EngineeringRepairApprovalDecision.IsNativeVerifiedEvidence"/> as false.</item>
/// <item>The class performs no I/O of any kind: no socket, no process, no filesystem, no device.</item>
/// </list>
/// </summary>
public sealed class EngineeringRepairApprovalBindingVerifier
{
    private readonly IApprovalBindingVerifier _approvalVerifier;

    public EngineeringRepairApprovalBindingVerifier(IApprovalBindingVerifier approvalVerifier)
    {
        ArgumentNullException.ThrowIfNull(approvalVerifier);
        _approvalVerifier = approvalVerifier;
    }

    /// <summary>
    /// Overload for the <c>BuildRepairAgent</c> approval delegate: it observes the repair from the live
    /// objects and digests them with the same normalization the workflow persists, so the caller never
    /// transcribes a hash. Semantics are identical to the <see cref="EngineeringRepairApprovalFacts"/>
    /// overload.
    /// </summary>
    public Task<EngineeringRepairApprovalDecision> VerifyAndConsumeAsync(
        EngineeringRepairApprovalBinding binding,
        EngineeringProject project,
        LadderProgram sourceProgram,
        LadderProgram candidateProgram,
        BuildRepairDiff diff,
        EngineeringTarget target,
        int maxRepairRounds,
        ApprovalBinding? humanApproval,
        string? persistedProjectSha256 = null,
        DateTimeOffset? asOfUtc = null,
        CancellationToken cancellationToken = default)
    {
        EngineeringRepairApprovalFacts observed;
        try
        {
            observed = EngineeringRepairApprovalFacts.Observe(project, sourceProgram, candidateProgram, diff, target, maxRepairRounds, persistedProjectSha256);
        }
        catch (EngineeringRepairApprovalBindingException error)
        {
            return Task.FromResult(EngineeringRepairApprovalDecision.Deny(
                error.Code, $"Observed repair is not well-formed (fail-closed): {error.Message}", binding, asOfUtc ?? DateTimeOffset.UtcNow));
        }

        return VerifyAndConsumeAsync(binding, observed, humanApproval, asOfUtc, cancellationToken);
    }

    /// <summary>
    /// Evaluates an approved binding against the observed repair and, only if every field matches,
    /// consumes the external human approval. All cheap comparisons run first so a mismatched repair
    /// never burns a valid one-shot approval token.
    /// </summary>
    public async Task<EngineeringRepairApprovalDecision> VerifyAndConsumeAsync(
        EngineeringRepairApprovalBinding binding,
        EngineeringRepairApprovalFacts observed,
        ApprovalBinding? humanApproval,
        DateTimeOffset? asOfUtc = null,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = asOfUtc ?? DateTimeOffset.UtcNow;
        cancellationToken.ThrowIfCancellationRequested();

        if (binding is null)
            return EngineeringRepairApprovalDecision.Deny(
                EngineeringRepairApprovalCodes.BindingMissing,
                "A repair approval binding is required; evaluation fails closed.", null, now);

        if (observed is null)
            return EngineeringRepairApprovalDecision.Deny(
                EngineeringRepairApprovalCodes.FactsMissing,
                "Observed repair facts are required; the binding cannot be checked against reality.", binding, now);

        // 1. The approved scope must equal the repair that is actually about to be applied.
        List<string> mismatches = new();
        if (!string.Equals(binding.ProjectId, observed.ProjectId, StringComparison.Ordinal))
            mismatches.Add($"{EngineeringRepairApprovalCodes.ProjectMismatch}: approved project '{binding.ProjectId}' is not the executing project '{observed.ProjectId}'.");
        if (!binding.Target.Equals(observed.Target))
            mismatches.Add($"{EngineeringRepairApprovalCodes.TargetMismatch}: approved target fingerprint '{binding.Target.TargetSha256}' is not the executing target '{observed.Target.TargetSha256}'.");
        if (!string.Equals(binding.SourceProjectSha256, observed.SourceProjectSha256, StringComparison.Ordinal))
            mismatches.Add($"{EngineeringRepairApprovalCodes.SourceProjectHashMismatch}: the source project digest changed after approval.");
        if (!string.Equals(binding.SourceProgramSha256, observed.SourceProgramSha256, StringComparison.Ordinal))
            mismatches.Add($"{EngineeringRepairApprovalCodes.SourceProgramHashMismatch}: the source program digest changed after approval.");
        if (!string.Equals(binding.CandidateProgramSha256, observed.CandidateProgramSha256, StringComparison.Ordinal))
            mismatches.Add($"{EngineeringRepairApprovalCodes.CandidateHashMismatch}: the candidate program digest changed after approval.");
        if (!string.Equals(binding.DiffSha256, observed.DiffSha256, StringComparison.Ordinal))
            mismatches.Add($"{EngineeringRepairApprovalCodes.DiffHashMismatch}: the repair diff digest changed after approval.");
        if (binding.RepairRound != observed.RepairRound)
            mismatches.Add($"{EngineeringRepairApprovalCodes.RoundMismatch}: approval is for round {binding.RepairRound.ToString(CultureInfo.InvariantCulture)} but round {observed.RepairRound.ToString(CultureInfo.InvariantCulture)} is executing.");
        if (binding.MaxRepairRounds != observed.MaxRepairRounds)
            mismatches.Add($"{EngineeringRepairApprovalCodes.RoundCeilingMismatch}: the approved round ceiling of {binding.MaxRepairRounds.ToString(CultureInfo.InvariantCulture)} no longer matches the configured {observed.MaxRepairRounds.ToString(CultureInfo.InvariantCulture)}.");

        if (mismatches.Count > 0)
            return EngineeringRepairApprovalDecision.Deny(mismatches[0].Split(':')[0], "The repair no longer matches the approved binding; not authorized.", binding, now, mismatches);

        // 2. Re-check the digest self-consistency, so a binding reconstituted with a stale digest is caught.
        string recomputed = EngineeringRepairHashing.ComputeContentSha256(binding.CanonicalPayload);
        if (!string.Equals(recomputed, binding.BindingSha256, StringComparison.Ordinal))
            return EngineeringRepairApprovalDecision.Deny(
                EngineeringRepairApprovalCodes.ApprovalDigestMismatch,
                "The binding digest does not match the binding contents; the binding is not intact.", binding, now);

        // 3. Round ceiling and validity window.
        if (binding.MaxRepairRounds is < 1 or > EngineeringRepairApprovalBinding.MaxRepairRoundsCeiling
            || binding.RepairRound < 1 || binding.RepairRound > binding.MaxRepairRounds)
            return EngineeringRepairApprovalDecision.Deny(
                EngineeringRepairApprovalCodes.InvalidRound,
                $"Repair round {binding.RepairRound.ToString(CultureInfo.InvariantCulture)} is outside the approved 1..{binding.MaxRepairRounds.ToString(CultureInfo.InvariantCulture)} ceiling.", binding, now);

        if (binding.Lifetime <= TimeSpan.Zero || binding.Lifetime > EngineeringRepairApprovalBinding.MaxApprovalLifetime)
            return EngineeringRepairApprovalDecision.Deny(
                EngineeringRepairApprovalCodes.InvalidLifetime,
                "A repair approval must have a positive lifetime no longer than the 24 hour ceiling.", binding, now);

        if (binding.ExpiresAt <= now)
            return EngineeringRepairApprovalDecision.Deny(
                EngineeringRepairApprovalCodes.BindingExpired,
                $"The repair approval binding expired at {binding.ExpiresAt:O}.", binding, now);
        if (binding.IssuedAt > now)
            return EngineeringRepairApprovalDecision.Deny(
                EngineeringRepairApprovalCodes.BindingNotYetValid,
                "The repair approval binding is not yet valid.", binding, now);

        // 4. The reviewer must be a human identity, not a self-minted or automated marker.
        if (EngineeringRepairApprovalBinding.IsNonHumanIdentity(binding.Reviewer))
            return EngineeringRepairApprovalDecision.Deny(
                EngineeringRepairApprovalCodes.ReviewerSelfMinted,
                "The recorded reviewer is not a human identity.", binding, now);

        // 5. The externally produced approval must commit to exactly this binding, field for field.
        if (humanApproval is null)
            return EngineeringRepairApprovalDecision.Deny(
                EngineeringRepairApprovalCodes.ApprovalMissing,
                "No external approval binding was supplied; a repair approval cannot be inferred (fail-closed).", binding, now);

        if (humanApproval.Metadata is null)
            return EngineeringRepairApprovalDecision.Deny(
                EngineeringRepairApprovalCodes.ApprovalMetadataMissing,
                "The external approval carries no metadata, so human attestation cannot be checked (fail-closed).", binding, now);

        List<string> approvalFindings = new();
        if (!string.Equals(humanApproval.ActionKind, EngineeringRepairApprovalBinding.ApprovalActionKind, StringComparison.OrdinalIgnoreCase))
            approvalFindings.Add($"{EngineeringRepairApprovalCodes.ApprovalActionMismatch}: approval action kind is '{humanApproval.ActionKind}'.");
        if (!string.Equals(humanApproval.TargetId, binding.Target.Canonical, StringComparison.Ordinal))
            approvalFindings.Add($"{EngineeringRepairApprovalCodes.ApprovalTargetMismatch}: the approval is bound to a different target fingerprint.");
        if (!EngineeringRepairHashing.IsNormalizedSha256(humanApproval.ProjectHash)
            || !string.Equals(humanApproval.ProjectHash, binding.BindingSha256, StringComparison.Ordinal))
            approvalFindings.Add($"{EngineeringRepairApprovalCodes.ApprovalDigestMismatch}: the approval does not commit to this binding digest.");
        if (!string.Equals(humanApproval.ApprovalId, binding.ApprovalId, StringComparison.Ordinal))
            approvalFindings.Add($"{EngineeringRepairApprovalCodes.ApprovalIdMismatch}: the approval id differs from the binding.");
        if (!string.Equals(humanApproval.ApprovedBy, binding.Reviewer, StringComparison.Ordinal))
            approvalFindings.Add($"{EngineeringRepairApprovalCodes.ApprovalReviewerMismatch}: the approved-by identity differs from the binding reviewer.");
        if (humanApproval.IssuedAt != binding.IssuedAt || humanApproval.ExpiresAt != binding.ExpiresAt)
            approvalFindings.Add($"{EngineeringRepairApprovalCodes.ApprovalWindowMismatch}: the approval validity window differs from the binding.");

        if (!humanApproval.Metadata.TryGetValue("target_serial", out string? approvalSerial)
            || !string.Equals(approvalSerial, binding.Target.TargetSha256, StringComparison.Ordinal))
            approvalFindings.Add($"{EngineeringRepairApprovalCodes.ApprovalTargetMismatch}: the signed target_serial does not match the approved target fingerprint.");
        if (!humanApproval.Metadata.TryGetValue("nonce", out string? approvalNonce) || string.IsNullOrWhiteSpace(approvalNonce))
            approvalFindings.Add($"{EngineeringRepairApprovalCodes.ApprovalMetadataMissing}: the signed approval must carry a nonce.");

        // Advisory claims: absent is tolerated, present-but-lying is not.
        if (humanApproval.Metadata.TryGetValue("repair_binding_sha256", out string? claimDigest)
            && !string.Equals(claimDigest, binding.BindingSha256, StringComparison.Ordinal))
            approvalFindings.Add($"{EngineeringRepairApprovalCodes.ApprovalDigestMismatch}: the claimed repair_binding_sha256 does not match the binding.");
        if (humanApproval.Metadata.TryGetValue("repair_round", out string? claimRound)
            && claimRound != binding.RepairRound.ToString(CultureInfo.InvariantCulture))
            approvalFindings.Add($"{EngineeringRepairApprovalCodes.RoundMismatch}: the claimed repair_round does not match the binding.");
        if (humanApproval.Metadata.TryGetValue("repair_max_rounds", out string? claimCeiling)
            && claimCeiling != binding.MaxRepairRounds.ToString(CultureInfo.InvariantCulture))
            approvalFindings.Add($"{EngineeringRepairApprovalCodes.RoundCeilingMismatch}: the claimed repair_max_rounds does not match the binding.");

        foreach (string key in new[] { "approval_channel", "source", "origin" })
        {
            if (humanApproval.Metadata.TryGetValue(key, out string? channel) && EngineeringRepairApprovalBinding.IsNonHumanIdentity(channel))
                approvalFindings.Add($"{EngineeringRepairApprovalCodes.ApprovalClientAuthorized}: '{key}={channel}' is a client-side or self-minted authorization and is never accepted as human approval.");
        }
        if (humanApproval.Metadata.TryGetValue("is_human", out string? isHuman)
            && !string.Equals(isHuman, "true", StringComparison.OrdinalIgnoreCase))
            approvalFindings.Add($"{EngineeringRepairApprovalCodes.ApprovalClientAuthorized}: the approval explicitly declares a non-human origin.");
        if (humanApproval.Metadata.TryGetValue("is_vendor_native_evidence", out string? nativeClaim)
            && string.Equals(nativeClaim, "true", StringComparison.OrdinalIgnoreCase))
            approvalFindings.Add($"{EngineeringRepairApprovalCodes.ApprovalClientAuthorized}: a repair approval must not claim vendor-native evidence.");

        if (approvalFindings.Count > 0)
            return EngineeringRepairApprovalDecision.Deny(approvalFindings[0].Split(':')[0], "The external approval does not commit to this repair binding.", binding, now, approvalFindings);

        // 6. Delegation: the existing verifier still decides signature, attestation and replay.
        ApprovalVerificationResult external;
        try
        {
            external = await _approvalVerifier.VerifyAndConsumeAsync(
                humanApproval,
                binding.Target.Canonical,
                EngineeringRepairApprovalBinding.ApprovalActionKind,
                binding.BindingSha256,
                now,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return EngineeringRepairApprovalDecision.Deny(
                EngineeringRepairApprovalCodes.ApprovalVerifierUnavailable,
                $"The external approval verifier failed unexpectedly (fail-closed): {error.Message}", binding, now);
        }

        if (!external.IsValid)
        {
            string code = external.ErrorReason is not null && external.ErrorReason.Contains("already been consumed", StringComparison.Ordinal)
                ? EngineeringRepairApprovalCodes.ApprovalReplayed
                : EngineeringRepairApprovalCodes.ApprovalVerifierRejected;
            return EngineeringRepairApprovalDecision.Deny(
                code,
                $"External approval verification rejected the repair (fail-closed): {external.ErrorReason ?? "no reason supplied"}.",
                binding, now, new[] { $"provider={external.ProviderName ?? "none"}" });
        }

        if (external.IsIntegrityOnly)
            return EngineeringRepairApprovalDecision.Deny(
                EngineeringRepairApprovalCodes.ApprovalIntegrityOnly,
                "An integrity-only symmetric approval proves bytes, not a human engineer, and cannot authorize a repair.",
                binding, now, new[] { $"provider={external.ProviderName ?? "none"}" });

        if (!external.IsPhysicalApprovalValid)
            return EngineeringRepairApprovalDecision.Deny(
                EngineeringRepairApprovalCodes.ApprovalNotPhysical,
                "The approval was not verified and consumed as a physical human approval; a dry-run precheck never authorizes.",
                binding, now, new[] { $"provider={external.ProviderName ?? "none"}" });

        // 7. Grant. The evidence ceiling stays false regardless of what was verified.
        return EngineeringRepairApprovalDecision.Grant(
            binding,
            now,
            external.ProviderName ?? "external-approval-verifier",
            new[]
            {
                "A_REPAIR_APPROVAL_BOUND: digests, target, round and validity window all matched.",
                $"external_provider={external.ProviderName ?? "unspecified"}",
                "nativeVerifiedEvidence=false",
            });
    }
}

/// <summary>Raised for a malformed repair binding. Never thrown for a policy rejection.</summary>
public sealed class EngineeringRepairApprovalBindingException : ArgumentException
{
    public EngineeringRepairApprovalBindingException(string code, string message)
        : base(message) => Code = code;

    /// <summary>One of <see cref="EngineeringRepairApprovalCodes"/>.</summary>
    public string Code { get; }
}
