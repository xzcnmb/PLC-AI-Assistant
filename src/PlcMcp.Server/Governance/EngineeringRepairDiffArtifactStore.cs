using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Generation;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Vendors.Abstractions;

namespace PlcMcp.Server.Governance;

public sealed partial class EngineeringProjectArtifactStore
{
    public const int MaxDiffArtifactBytes = 1_048_576;
    private const string RepairDiffKind = "repair-diff-json";
    private const string RepairDiffPrefix = "repair-diff-";
    private static readonly JsonSerializerOptions RepairDiffJsonOptions = new(EngineeringJson.Options)
    {
        MaxDepth = 64,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>
    /// Stores a bounded snapshot of one repair record. This method validates evidence and publishes
    /// it through the existing job commit gate; it neither authorizes nor applies the repair.
    /// Applied/ValidationPassed fields remain caller-reported facts, never proof of human approval.
    /// </summary>
    public StoredEngineeringArtifact SaveRepairDiffEvidence(
        EngineeringProject project,
        EngineeringTarget target,
        BuildRepairDiff diff)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(diff);
        string projectId = ValidateProjectId(project.ProjectId);
        if (diff.RepairRound is < 1 or > BuildRepairAgentOptions.MaximumAllowedRepairRounds)
            throw RepairDiffError("E_REPAIR_DIFF_ROUND", "Repair evidence requires a round within 1..3.", "diff.repairRound");
        RepairRequireBoundedText(diff);

        StoredEngineeringProjectSnapshot snapshot = ReadMatchingRepairProjectSnapshot(project);
        if (EngineeringModelValidator.ValidateStrict(snapshot.Project).Any(value => value.Severity == DiagnosticSeverity.Error))
            throw RepairDiffError("E_REPAIR_DIFF_PROJECT", "Repair evidence requires a valid persisted project.");
        RepairValidateTarget(snapshot.Project, target);

        LadderProgram before = RepairParseProgram(diff.BeforeJson, snapshot.Project.Variables, "diff.beforeJson");
        LadderProgram after = RepairParseProgram(diff.AfterJson, snapshot.Project.Variables, "diff.afterJson");
        EngineeringRepairTargetFingerprint fingerprint;
        string diffSha256;
        try
        {
            fingerprint = EngineeringRepairTargetFingerprint.From(target);
            diffSha256 = EngineeringRepairHashing.ComputeDiffSha256(diff);
        }
        catch (EngineeringRepairApprovalBindingException)
        {
            throw RepairDiffError("E_REPAIR_DIFF_TARGET_OR_HASH", "Repair target or hash input does not satisfy its bounded canonical contract.", "target");
        }
        string beforeProgramSha256 = EngineeringRepairHashing.ComputeProgramSha256(before);
        string afterProgramSha256 = EngineeringRepairHashing.ComputeProgramSha256(after);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = "1.0",
            artifactKind = RepairDiffKind,
            projectId,
            sourceProjectSha256 = snapshot.Artifact.Sha256,
            beforeProgramSha256,
            afterProgramSha256,
            diffSha256,
            diffRecordSha256 = EngineeringRepairHashing.ComputeDiffRecordSha256(diff),
            hashScopes = new
            {
                sourceProjectSha256 = "SHA-256 of the exact bytes read by ReadProjectSnapshot; matches its persisted artifact descriptor.",
                beforeProgramSha256 = "EngineeringRepairHashing.ComputeProgramSha256: SHA-256 of EngineeringJson.Serialize of the strictly decoded before LadderProgram.",
                afterProgramSha256 = "EngineeringRepairHashing.ComputeProgramSha256: SHA-256 of EngineeringJson.Serialize of the strictly decoded after LadderProgram.",
                diffSha256 = "EngineeringRepairHashing.ComputeDiffSha256(BuildRepairDiff): lowercase SHA-256 of EngineeringJson.Serialize({scheme=engineering-repair-diff-v1, repairRound, summary, isSemanticChange, beforeJson, afterJson, diffText, approvalRequired}). Applied and ValidationPassed are excluded so the reviewed content digest remains stable after approval.",
                diffRecordSha256 = "EngineeringRepairHashing.ComputeDiffRecordSha256(BuildRepairDiff): engineering-repair-diff-record-v1 over the stable diffSha256 plus Applied and ValidationPassed; record identity only, never the approval binding digest.",
                targetSha256 = "EngineeringRepairTargetFingerprint.TargetSha256, domain plc-mcp:engineering-repair-target:v1; includes exact vendor/productLine/CPU/IDE name/version and the explicit optional runtime version."
            },
            target,
            targetSha256 = fingerprint.TargetSha256,
            targetCanonical = fingerprint.Canonical,
            diff,
            isVendorNativeArtifact = false,
            isVendorNativePackage = false,
            vendorCompile = new { status = "not_run" },
            reviewStatus = "pending",
            approvalStatus = "not_verified",
            authorizationEffect = "none",
            stateDisclosure = "The stable diffSha256 binds reviewed content and excludes Applied/ValidationPassed; those lifecycle changes alter diffRecordSha256 and the complete artifact identity only. Changes to repairRound, summary, isSemanticChange, beforeJson, afterJson, diffText or approvalRequired require a new reviewed digest. Applied=true does not verify approval, and neither the record digest nor artifact hash replaces the approval binding digest."
        }, RepairDiffJsonOptions);
        if (bytes.Length is 0 or > MaxDiffArtifactBytes)
            throw RepairDiffError("E_REPAIR_DIFF_BUDGET", $"Repair evidence must contain 1..{MaxDiffArtifactBytes} UTF-8 bytes.", "diff");

        string sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string path = GetGeneratedFilePath(projectId, RepairDiffPrefix + sha256, "json");
        lock (_reportSync)
        {
            RejectArtifactLinks(path);
            if (File.Exists(path))
                return ReadRepairDiffArtifact(projectId, path);
            if (GetArtifacts(projectId).Count >= MaxStoredArtifactsPerProject)
                throw RepairDiffError("E_ARTIFACT_BUDGET", $"A project may contain at most {MaxStoredArtifactsPerProject} stored artifacts.");

            string? temporaryPath = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                RejectArtifactLinks(path);
                temporaryPath = path + ".tmp_" + Guid.NewGuid().ToString("N");
                RejectArtifactLinks(temporaryPath);
                using (var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    file.Write(bytes);
                    file.Flush(flushToDisk: true);
                }
                RejectArtifactLinks(path);
                try
                {
                    CommitNewFile(temporaryPath, path);
                }
                catch (IOException) when (File.Exists(path))
                {
                    return ReadRepairDiffArtifact(projectId, path);
                }
                return ReadRepairDiffArtifact(projectId, path);
            }
            catch (IOException)
            {
                throw RepairDiffError("E_ARTIFACT_WRITE", "Repair evidence could not be persisted.", "diff");
            }
            catch (UnauthorizedAccessException)
            {
                throw RepairDiffError("E_ARTIFACT_WRITE", "Repair evidence path is unavailable.", "diff");
            }
            finally
            {
                if (temporaryPath is not null && File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }
    }

    /// <summary>Checks the immutable source without creating or rewriting any project file.</summary>
    internal StoredEngineeringProjectSnapshot ReadMatchingRepairProjectSnapshot(EngineeringProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        StoredEngineeringProjectSnapshot snapshot = ReadProjectSnapshot(project.ProjectId);
        if (!snapshot.Content.AsSpan().SequenceEqual(SerializeCanonicalProject(project)))
            throw RepairDiffError("E_PROJECT_CONFLICT", "Repair project does not match the immutable stored source.");
        return snapshot;
    }

    // Used by the shared catalog enumerator as well as idempotent publication.
    private StoredEngineeringArtifact ReadRepairDiffArtifact(string projectId, string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        if (!name.StartsWith(RepairDiffPrefix, StringComparison.Ordinal)
            || !string.Equals(Path.GetExtension(path), ".json", StringComparison.Ordinal))
            throw RepairDiffError("E_ARTIFACT_CORRUPT", "Repair evidence has an invalid content-addressed path.", "artifacts");
        string expectedSha = name[RepairDiffPrefix.Length..];
        if (expectedSha.Length != 64 || expectedSha.Any(character => !char.IsAsciiHexDigit(character) || char.IsUpper(character)))
            throw RepairDiffError("E_ARTIFACT_CORRUPT", "Repair evidence path must contain a lowercase SHA-256.", "artifacts");
        string expectedPath = GetGeneratedFilePath(projectId, name, "json");
        if (!string.Equals(Path.GetFullPath(path), expectedPath, StringComparison.OrdinalIgnoreCase))
            throw RepairDiffError("E_ARTIFACT_PATH", "Repair evidence is outside its controlled project directory.", "artifacts");
        byte[] content = ReadControlledFile(path, MaxDiffArtifactBytes, "E_ARTIFACT_NOT_FOUND");
        string actualSha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        if (!string.Equals(actualSha, expectedSha, StringComparison.Ordinal))
            throw RepairDiffError("E_ARTIFACT_CORRUPT", "Repair evidence bytes do not match their content-addressed path.", "artifacts");
        return new(name, RepairDiffKind, Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/'), actualSha, content.LongLength, true);
    }

    private static void RepairRequireBoundedText(BuildRepairDiff diff)
    {
        if (diff.BeforeJson is null || diff.AfterJson is null || diff.DiffText is null || diff.Summary is null
            || string.IsNullOrWhiteSpace(diff.BeforeJson) || string.IsNullOrWhiteSpace(diff.AfterJson))
            throw RepairDiffError("E_REPAIR_DIFF_SHAPE", "Repair evidence requires non-null text and before/after JSON snapshots.", "diff");
        long characters = (long)diff.BeforeJson.Length + diff.AfterJson.Length + diff.DiffText.Length + diff.Summary.Length;
        if (characters > MaxDiffArtifactBytes)
            throw RepairDiffError("E_REPAIR_DIFF_BUDGET", "Repair evidence exceeds its input text budget.", "diff");
        try
        {
            var strictUtf8 = new UTF8Encoding(false, true);
            long bytes = (long)strictUtf8.GetByteCount(diff.BeforeJson) + strictUtf8.GetByteCount(diff.AfterJson)
                + strictUtf8.GetByteCount(diff.DiffText) + strictUtf8.GetByteCount(diff.Summary);
            if (bytes > MaxDiffArtifactBytes)
                throw RepairDiffError("E_REPAIR_DIFF_BUDGET", "Repair evidence exceeds its UTF-8 input budget.", "diff");
        }
        catch (EncoderFallbackException)
        {
            throw RepairDiffError("E_REPAIR_DIFF_SHAPE", "Repair evidence contains invalid Unicode.", "diff");
        }
    }

    private static LadderProgram RepairParseProgram(string json, IReadOnlyList<EngineeringVariable> variables, string path)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
            if (!EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Ladder, document.RootElement).Passed)
                throw RepairDiffError("E_REPAIR_DIFF_PROGRAM", "Repair snapshot does not satisfy the Ladder schema.", path);
            LadderProgram program = JsonSerializer.Deserialize<LadderProgram>(json, RepairDiffJsonOptions) ?? throw new JsonException();
            if (!LadderValidator.Validate(program, variables).Passed)
                throw RepairDiffError("E_REPAIR_DIFF_PROGRAM", "Repair snapshot fails structural or declared-variable validation.", path);
            return program;
        }
        catch (JsonException)
        {
            throw RepairDiffError("E_REPAIR_DIFF_PROGRAM", "Repair snapshot must be valid bounded Ladder JSON.", path);
        }
    }

    private static void RepairValidateTarget(EngineeringProject project, EngineeringTarget target)
    {
        if (project.Vendor != target.Vendor
            || project.ProductLine is not null && project.ProductLine != target.ProductLine
            || project.CpuModel is not null && project.CpuModel != target.CpuModel
            || project.EngineeringSoftware is { } software && (software.Name != target.IdeName || software.Version != target.IdeVersion))
            throw RepairDiffError("E_REPAIR_DIFF_TARGET", "Exact repair target conflicts with the persisted project identity.", "target");
    }

    private static EngineeringProjectStoreException RepairDiffError(string code, string message, string path = "projectId") => new(code, message, path);
}
