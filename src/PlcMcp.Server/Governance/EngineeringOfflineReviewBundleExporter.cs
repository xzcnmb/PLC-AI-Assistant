using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;

namespace PlcMcp.Server.Governance;

/// <summary>Host configuration only. Limits can be lowered, never raised above the hard ceilings.</summary>
public sealed record EngineeringOfflineReviewBundleOptions(
    int MaxArtifacts = 64,
    int MaxArtifactBytes = EngineeringProjectArtifactStore.MaxReportBytes,
    int MaxTotalBytes = 64 * 1024 * 1024,
    int MaxManifestBytes = 1024 * 1024,
    int MaxZipBytes = 64 * 1024 * 1024);

/// <summary>Complete in-memory ZIP; no caller-supplied output path and no source modifications.</summary>
public sealed record EngineeringOfflineReviewBundle(byte[] ZipBytes, string Sha256, string ManifestSha256);

public sealed class EngineeringOfflineReviewBundleException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Purely offline export of explicitly selected persisted artifacts plus the mandatory project source.
/// Inject the store and its same host-owned root; neither the root nor limits belong in an MCP request.
/// The root must be access-controlled against concurrent external mutation. Reparse points (including
/// ancestors) are rejected, but portable FileStream APIs cannot eliminate a hostile directory-swap race.
/// Catalog preflight applies byte limits to non-archive candidates before the store reads any of them.
/// This exporter neither verifies approvals nor invokes an IDE, network, PLC, or executable artifact.
/// </summary>
public sealed class EngineeringOfflineReviewBundleExporter
{
    public const int MaxBundleBytes = 64 * 1024 * 1024;
    private const int MaxManifestBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    private static readonly DateTimeOffset ZipEpoch = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly EngineeringProjectArtifactStore _store;
    private readonly string _root;
    private readonly EngineeringOfflineReviewBundleOptions _limits;

    public EngineeringOfflineReviewBundleExporter(
        EngineeringProjectArtifactStore store,
        string artifactRoot,
        EngineeringOfflineReviewBundleOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactRoot);
        _store = store;
        _root = Path.GetFullPath(artifactRoot);
        _limits = options ?? new();
        if (_limits.MaxArtifacts is < 1 or > EngineeringProjectArtifactStore.MaxStoredArtifactsPerProject
            || _limits.MaxArtifactBytes is < 1 or > EngineeringProjectArtifactStore.MaxReportBytes
            || _limits.MaxTotalBytes is < 1 or > MaxBundleBytes
            || _limits.MaxManifestBytes is < 1 or > MaxManifestBytes
            || _limits.MaxZipBytes is < 1 or > MaxBundleBytes)
            throw new ArgumentOutOfRangeException(nameof(options), "Offline bundle limits must be positive and within hard ceilings.");
        EnsureNoLinks(_root);
    }

    /// <summary>
    /// IDs are exact, case-sensitive catalog IDs, not paths. Source is always included, even for an
    /// empty selection. Missing IDs, case collisions, changed content and budget violations fail closed;
    /// no partial archive is returned. Manifest hashes cover every payload; its own hash is returned
    /// separately to avoid a self-referential hash. ZIP bytes are deterministic for the same snapshot.
    /// Existing offline review ZIPs are excluded from the input catalog to prevent recursive bundles;
    /// explicitly selecting one is rejected with E_BUNDLE_ARTIFACT_KIND.
    /// </summary>
    public EngineeringOfflineReviewBundle Export(
        string projectId,
        IReadOnlyCollection<string> artifactIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(projectId) || projectId.Length > EngineeringProjectArtifactStore.MaxProjectIdChars)
            throw new ArgumentException("A valid projectId is required.", nameof(projectId));
        ArgumentNullException.ThrowIfNull(artifactIds);
        if (artifactIds.Count > _limits.MaxArtifacts)
            throw Error("E_BUNDLE_COUNT", "Too many selected artifacts.");
        var requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in artifactIds)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                throw Error("E_BUNDLE_ARTIFACT_ID", "Only catalog artifact IDs are accepted; paths are prohibited.");
            if (IsOfflineReviewBundleId(id))
                throw Error("E_BUNDLE_ARTIFACT_KIND", "An offline review ZIP cannot be selected as a bundle input.");
            if (!requested.Add(id)) throw Error("E_BUNDLE_DUPLICATE", "Duplicate or case-colliding artifact IDs.");
        }

        string directoryId = Hash(Encoding.UTF8.GetBytes(projectId));
        Preflight(directoryId, cancellationToken);
        IReadOnlyList<StoredEngineeringArtifact> catalog = _store.GetArtifacts(projectId, includeReviewBundles: false);
        var byId = new Dictionary<string, StoredEngineeringArtifact>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "manifest.json" };
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (StoredEngineeringArtifact artifact in catalog)
        {
            if (artifact.Kind == "offline-review-bundle-zip")
            {
                if (requested.Contains(artifact.ArtifactId))
                    throw Error("E_BUNDLE_ARTIFACT_KIND", "An offline review ZIP cannot be selected as a bundle input.");
                continue;
            }
            string entryName = ValidateArtifact(artifact, directoryId);
            if (!ids.Add(artifact.ArtifactId) || !names.Add(entryName))
                throw Error("E_BUNDLE_DUPLICATE", "Catalog contains duplicate or case-colliding IDs or ZIP names.");
            byId.Add(artifact.ArtifactId, artifact);
        }
        StoredEngineeringArtifact source = catalog.SingleOrDefault(a => a.Kind == "engineering-project-json")
            ?? throw Error("E_BUNDLE_PROJECT_NOT_FOUND", "A persisted project source is required.");
        foreach (string id in artifactIds)
            if (!byId.ContainsKey(id)) throw Error("E_BUNDLE_ARTIFACT_NOT_FOUND", "Selected artifact is not in this project's catalog.");
        var selected = artifactIds.Append(source.ArtifactId).Distinct(StringComparer.Ordinal)
            .Select(id => byId[id]).OrderBy(a => a.RelativePath, StringComparer.Ordinal).ToArray();
        if (selected.Length > _limits.MaxArtifacts)
            throw Error("E_BUNDLE_COUNT", "Selected artifacts plus mandatory source exceed the artifact limit.");

        var payloads = new List<Payload>(selected.Length);
        long total = 0;
        foreach (StoredEngineeringArtifact artifact in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = Path.Combine(_root, artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            EnsureNoLinks(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != artifact.Size) throw Error("E_BUNDLE_CHANGED", "Artifact size changed after catalog lookup.");
            using var content = new LimitedMemoryStream(_limits.MaxArtifactBytes);
            byte[] buffer = new byte[8192];
            int count;
            while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                total += count;
                if (total > _limits.MaxTotalBytes) throw Error("E_BUNDLE_SIZE", "Payload bytes exceed the total budget.");
                content.Write(buffer, 0, count);
            }
            EnsureNoLinks(path);
            byte[] bytes = content.ToArray();
            if (bytes.LongLength != artifact.Size || Hash(bytes) != artifact.Sha256)
                throw Error("E_BUNDLE_CHANGED", "Artifact content changed after catalog lookup.");
            payloads.Add(new(artifact, ValidateArtifact(artifact, directoryId), bytes));
        }

        byte[] manifest = BuildManifest(projectId, payloads, cancellationToken);
        if (total + manifest.Length > _limits.MaxTotalBytes)
            throw Error("E_BUNDLE_SIZE", "Payload and manifest bytes exceed the total budget.");
        using var output = new LimitedMemoryStream(_limits.MaxZipBytes);
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "manifest.json", manifest, cancellationToken);
            foreach (Payload payload in payloads) WriteEntry(zip, payload.EntryName, payload.Bytes, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        byte[] zipBytes = output.ToArray();
        return new(zipBytes, Hash(zipBytes), Hash(manifest));
    }

    private void Preflight(string directoryId, CancellationToken token)
    {
        string directory = Path.Combine(_root, "projects", directoryId);
        string project = Path.Combine(directory, "project.json");
        EnsureNoLinks(_root);
        EnsureNoLinks(directory);
        EnsureNoLinks(project);
        if (!File.Exists(project)) throw Error("E_BUNDLE_PROJECT_NOT_FOUND", "Persisted project source not found in the configured root.");
        long total = CheckFile(project, EngineeringProjectArtifactStore.MaxProjectBytes);
        string artifacts = Path.Combine(directory, "artifacts");
        EnsureNoLinks(artifacts);
        if (!Directory.Exists(artifacts)) return;
        int count = 0;
        foreach (string path in Directory.EnumerateFileSystemEntries(artifacts))
        {
            token.ThrowIfCancellationRequested();
            if (++count >= EngineeringProjectArtifactStore.MaxStoredArtifactsPerProject)
                throw Error("E_BUNDLE_COUNT", "Artifact directory exceeds the bounded catalog budget.");
            EnsureNoLinks(path);
            string name = Path.GetFileName(path);
            if (name.Contains(".tmp_", StringComparison.Ordinal)) continue;
            // Keep bounded enumeration/link checks, but never charge prior ZIPs to payload read budgets.
            if (IsOfflineReviewBundleId(name) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.StartsWith("generated-", StringComparison.Ordinal)
                || name.StartsWith("simulation-report-", StringComparison.Ordinal)
                || name.StartsWith("simulation-result-", StringComparison.Ordinal)
                || name.StartsWith("simulation-preview-", StringComparison.Ordinal))
                total += CheckFile(path, _limits.MaxArtifactBytes);
            else if (name.StartsWith("repair-diff-", StringComparison.Ordinal))
                total += CheckFile(path, _limits.MaxArtifactBytes);
            if (total > _limits.MaxTotalBytes) throw Error("E_BUNDLE_SIZE", "Catalog candidates exceed the total read budget.");
        }
    }

    private long CheckFile(string path, int ceiling)
    {
        var file = new FileInfo(path);
        if (file.Length <= 0 || file.Length > Math.Min(ceiling, _limits.MaxArtifactBytes) || file.Length > _limits.MaxTotalBytes)
            throw Error("E_BUNDLE_SIZE", "Artifact file exceeds the configured read budget.");
        return file.Length;
    }

    private string ValidateArtifact(StoredEngineeringArtifact artifact, string directoryId)
    {
        if (!artifact.Persisted || artifact.Size <= 0 || artifact.Size > _limits.MaxArtifactBytes
            || artifact.Sha256.Length != 64 || artifact.Sha256.Any(c => !char.IsAsciiHexDigit(c) || char.IsUpper(c)))
            throw Error("E_BUNDLE_METADATA", "Artifact persistence, size or SHA-256 metadata is invalid.");
        (string prefix, string extension) = artifact.Kind switch
        {
            "engineering-project-json" => ("project-", "json"),
            "ladder-ir-json" => ("generated-ladder-", "json"),
            "structured-text" => ("generated-st-", "st"),
            "plcopen-ld-xml" => ("generated-plcopen-", "xml"),
            "repair-diff-json" => ("repair-diff-", "json"),
            "simulation-preview-svg" => ("simulation-preview-svg-", "svg"),
            "simulation-result-json" => ("simulation-result-json-", "json"),
            "simulation-report-json" => ("simulation-report-json-", "json"),
            "simulation-report-markdown" => ("simulation-report-markdown-", "md"),
            "simulation-report-html" => ("simulation-report-html-", "html"),
            _ => throw Error("E_BUNDLE_KIND", "Artifact kind is not allowed in an offline review bundle.")
        };
        bool source = artifact.Kind == "engineering-project-json";
        string expectedId = source ? $"project-{directoryId[..16]}-model" : prefix + artifact.Sha256;
        string entryName = source ? "project/project.json" : $"artifacts/{expectedId}.{extension}";
        string relative = source ? $"projects/{directoryId}/project.json" : $"projects/{directoryId}/{entryName}";
        if (artifact.ArtifactId != expectedId || artifact.RelativePath != relative)
            throw Error("E_BUNDLE_PATH", "Artifact metadata does not match the controlled project layout.");
        return entryName;
    }

    private byte[] BuildManifest(string projectId, List<Payload> payloads, CancellationToken token)
    {
        Payload source = payloads.Single(p => p.Artifact.Kind == "engineering-project-json");
        EngineeringProject project = Deserialize<EngineeringProject>(source.Bytes);
        if (project.ProjectId != projectId || !EngineeringModelValidator.HasValidProjectShape(project)
            || project.Requirements.Any(r => string.IsNullOrWhiteSpace(r.Id)))
            throw Error("E_BUNDLE_CONTENT", "Stored project identity or collection shape is invalid.");
        var warnings = new List<BundleWarning>();
        void Warn(string code, string message, string path) => warnings.Add(new(code, message, path));
        var modelLinks = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var ladderLinks = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        void Link(Dictionary<string, List<string>> target, IEnumerable<string>? requirements, string reference)
        {
            foreach (string id in requirements ?? [])
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (!target.TryGetValue(id, out List<string>? links)) target[id] = links = [];
                if (!links.Contains(reference, StringComparer.Ordinal)) links.Add(reference);
            }
        }
        foreach (var variable in project.Variables) Link(modelLinks, variable.SourceRequirementIds, "variables/" + variable.Symbol);
        foreach (var interlock in project.Interlocks) Link(modelLinks, interlock.SourceRequirementIds, "interlocks/" + interlock.Id);
        foreach (var alarm in project.Alarms) Link(modelLinks, alarm.SourceRequirementIds, "alarms/" + alarm.Id);
        foreach (Payload payload in payloads.Where(p => p.Artifact.Kind == "ladder-ir-json"))
        {
            token.ThrowIfCancellationRequested();
            LadderProgram program = Deserialize<LadderProgram>(payload.Bytes);
            if (program.Networks is null || program.Networks.Any(n => n is null || n.Nodes is null || n.Nodes.Any(node => node is null)))
                throw Error("E_BUNDLE_CONTENT", "Stored IR network or node collection shape is invalid.");
            foreach (var network in program.Networks)
                foreach (var node in network?.Nodes ?? [])
                    if (node is not null) Link(ladderLinks, node.SourceRequirementIds, payload.Artifact.ArtifactId);
        }
        var requirementIds = project.Requirements.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string unknown in modelLinks.Keys.Concat(ladderLinks.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Where(id => !requirementIds.Contains(id)))
            Warn("W_REQUIREMENT_TRACE_UNKNOWN", "A model or IR trace references an undeclared requirement.", "requirements/" + unknown);
        var coverage = project.Requirements.Select(requirement =>
        {
            string[] models = modelLinks.GetValueOrDefault(requirement.Id)?.ToArray() ?? [];
            string[] ladder = ladderLinks.GetValueOrDefault(requirement.Id)?.ToArray() ?? [];
            if (models.Length == 0 && ladder.Length == 0)
                Warn("W_REQUIREMENT_UNCOVERED", "Requirement has no stored model or selected IR trace.", "requirements/" + requirement.Id);
            if ((requirement.UnresolvedQuestions?.Count ?? 0) > 0)
                Warn("W_REQUIREMENT_QUESTIONS", "Requirement has unresolved clarification questions.", "requirements/" + requirement.Id);
            return new { requirementId = requirement.Id, modelReferences = models, ladderArtifactIds = ladder,
                declaredTraceLinks = requirement.TraceLinks ?? [], testCoverage = "not_verified" };
        }).ToArray();
        string[] unconfirmed = project.Variables.Where(v => v.Direction != EngineeringVariableDirection.Internal && string.IsNullOrWhiteSpace(v.Address))
            .Select(v => v.Symbol).ToArray();
        foreach (string symbol in unconfirmed) Warn("W_ADDRESS_UNCONFIRMED", "Physical address is unconfirmed and remains unset.", "variables/" + symbol + "/address");
        Warn("W_TEST_COVERAGE_UNVERIFIED", "Stored artifacts do not prove requirement-to-test coverage or current project/program binding.", "requirementCoverage");
        Warn("W_APPROVAL_UNVERIFIED", "No approval verifier was invoked; this archive is pending human review.", "approvalStatus");
        var reports = new List<ReportEvidence>();
        foreach (Payload payload in payloads.Where(p => p.Artifact.Kind.StartsWith("simulation-report-", StringComparison.Ordinal) || p.Artifact.Kind == "simulation-result-json"))
        {
            token.ThrowIfCancellationRequested();
            int? level = null;
            string status = "unknown";
            if (payload.Artifact.Kind.EndsWith("-json", StringComparison.Ordinal))
            {
                using JsonDocument document = ParseObject(payload.Bytes);
                JsonElement root = document.RootElement;
                if (root.TryGetProperty("simulationLevel", out JsonElement levelValue) && levelValue.ValueKind == JsonValueKind.Number
                    && levelValue.TryGetInt32(out int number) && number is 0 or 1) level = number;
                else if (root.TryGetProperty("scenarioId", out JsonElement scenario) && scenario.ValueKind == JsonValueKind.String
                    && scenario.GetString() == "level0-structural-validation") level = 0;
                else if (payload.Artifact.Kind == "simulation-result-json" && root.TryGetProperty("scanCount", out JsonElement scans)
                    && scans.ValueKind == JsonValueKind.Number && scans.TryGetInt32(out int scanCount) && scanCount > 0) level = 1;
                JsonElement result = root.TryGetProperty("summary", out JsonElement summary) && summary.ValueKind == JsonValueKind.Object ? summary : root;
                if (result.TryGetProperty("passed", out JsonElement passed) && passed.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    status = passed.GetBoolean() ? "passed" : "failed";
            }
            reports.Add(new(payload.Artifact.ArtifactId, level, status, "stored_evidence_only"));
        }
        foreach (int level in new[] { 0, 1 })
            if (!reports.Any(r => r.SimulationLevel == level)) Warn($"W_LEVEL{level}_EVIDENCE_MISSING", $"No identified Level {level} JSON evidence was selected.", "testResults");
        foreach (string kind in new[] { "ladder-ir-json", "structured-text", "simulation-preview-svg" })
            if (!payloads.Any(p => p.Artifact.Kind == kind)) Warn("W_ARTIFACT_KIND_MISSING", $"No stored {kind} artifact was selected; none was generated by export.", "artifacts");
        var manifest = new
        {
            schemaVersion = "1.0", packageKind = "offline_review_bundle", projectId,
            projectSchemaVersion = project.SchemaVersion, sourceSha256 = source.Artifact.Sha256,
            toolchain = new { exporter = nameof(EngineeringOfflineReviewBundleExporter), exporterVersion = typeof(EngineeringOfflineReviewBundleExporter).Assembly.GetName().Version?.ToString(), runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription, declaredEngineeringSoftware = project.EngineeringSoftware },
            isVendorNativePackage = false, containsVendorExecutablePackage = false, isVendorBehaviorEquivalent = false,
            vendorCompile = "not_run", reviewStatus = "pending", approvalStatus = "not_verified",
            disclaimer = "This is not a vendor native or executable engineering package. No vendor IDE compile, physical PLC verification, approval verification or download was performed. SVG and ST do not establish native Ladder support.",
            assignedAddressVerification = "not_verified", requirementCoverage = coverage, unconfirmedAddresses = unconfirmed,
            testResults = reports,
            artifacts = payloads.Select(p => new { p.Artifact.ArtifactId, p.Artifact.Kind, p.EntryName, p.Artifact.Size, p.Artifact.Sha256 }).ToArray(),
            hashScope = "Each artifacts[].sha256 covers the exact uncompressed ZIP entry bytes. Manifest and archive SHA-256 are returned separately.",
            warnings
        };
        using var output = new LimitedMemoryStream(_limits.MaxManifestBytes);
        JsonSerializer.Serialize(output, manifest, JsonOptions);
        return output.ToArray();
    }

    private static T Deserialize<T>(byte[] bytes)
    {
        try { return JsonSerializer.Deserialize<T>(bytes, EngineeringJson.Options) ?? throw Error("E_BUNDLE_CONTENT", "Stored structured artifact is null."); }
        catch (JsonException) { throw Error("E_BUNDLE_CONTENT", "Stored structured artifact is invalid JSON or has an invalid shape."); }
    }

    private static JsonDocument ParseObject(byte[] bytes)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(bytes); }
        catch (JsonException) { throw Error("E_BUNDLE_CONTENT", "Stored report is invalid JSON."); }
        if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
        document.Dispose();
        throw Error("E_BUNDLE_CONTENT", "Stored report must be a JSON object.");
    }

    private static void EnsureNoLinks(string path)
    {
        string? current = Path.GetFullPath(path);
        while (current is not null)
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw Error("E_BUNDLE_PATH", "Links and reparse points are prohibited in the controlled artifact path.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            current = Path.GetDirectoryName(current);
        }
    }

    private static void WriteEntry(ZipArchive zip, string name, byte[] bytes, CancellationToken token)
    {
        ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = ZipEpoch;
        using Stream stream = entry.Open();
        for (int offset = 0; offset < bytes.Length; offset += 8192)
        {
            token.ThrowIfCancellationRequested();
            stream.Write(bytes, offset, Math.Min(8192, bytes.Length - offset));
        }
    }

    private static bool IsOfflineReviewBundleId(string id) => id.StartsWith("offline-review-bundle-", StringComparison.OrdinalIgnoreCase);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static EngineeringOfflineReviewBundleException Error(string code, string message) => new(code, message);
    private sealed record Payload(StoredEngineeringArtifact Artifact, string EntryName, byte[] Bytes);
    private sealed record BundleWarning(string Code, string Message, string Path);
    private sealed record ReportEvidence(string ArtifactId, int? SimulationLevel, string ReportedStatus, string VerificationStatus);

    private sealed class LimitedMemoryStream(int limit) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }
        public override void WriteByte(byte value)
        {
            Check(1);
            base.WriteByte(value);
        }
        public override void SetLength(long value)
        {
            if (value < 0 || value > limit) throw Error("E_BUNDLE_SIZE", "Serialized output exceeds the byte budget.");
            base.SetLength(value);
        }
        private void Check(int count)
        {
            if (Position + count > limit) throw Error("E_BUNDLE_SIZE", "Serialized output exceeds the byte budget.");
        }
    }
}
