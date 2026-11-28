using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Workspace;

namespace PlcMcp.Server.Governance;

public delegate void EngineeringArtifactCommitGate(Action commit, Action rollback);

public sealed record StoredEngineeringArtifact(
    string ArtifactId,
    string Kind,
    string RelativePath,
    string Sha256,
    long Size,
    bool Persisted);

public sealed record PersistedEngineeringProject(
    string ProjectId,
    bool Created,
    StoredEngineeringArtifact Artifact);

public sealed class EngineeringProjectStoreException : Exception
{
    public EngineeringProjectStoreException(string code, string message, string path = "projectId") : base(message)
    {
        Code = code;
        Path = path;
    }

    public string Code { get; }
    public string Path { get; }
}

public sealed partial class EngineeringProjectArtifactStore
{
    public const int MaxProjectIdChars = 128;
    public const int MaxProjectBytes = 1_048_576;
    public const int MaxReportBytes = 16_000_000;
    public const int MaxReviewBundleBytes = 16_000_000;
    public const int MaxStoredArtifactsPerProject = 256;

    private readonly string _root;
    private readonly object _reportSync = new();
    private readonly AsyncLocal<EngineeringArtifactCommitGate?> _commitGate = new();

    public EngineeringProjectArtifactStore(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = Path.GetFullPath(root);
        Directory.CreateDirectory(_root);
    }

    /// <summary>Applies a job's cancellation/deadline guard to atomic artifact publication in this async flow.</summary>
    public IDisposable BeginCommitScope(EngineeringArtifactCommitGate? gate)
    {
        EngineeringArtifactCommitGate? previous = _commitGate.Value;
        _commitGate.Value = gate;
        return new CommitScope(this, previous);
    }

    private sealed class CommitScope(EngineeringProjectArtifactStore store, EngineeringArtifactCommitGate? previous) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            store._commitGate.Value = previous;
        }
    }

    private void CommitNewFile(string temporaryPath, string path)
    {
        void Commit() => File.Move(temporaryPath, path, overwrite: false);
        if (_commitGate.Value is { } gate)
            gate(Commit, () => File.Delete(path));
        else
            Commit();
    }

    public PersistedEngineeringProject SaveProject(EngineeringProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        string projectId = ValidateProjectId(project.ProjectId);
        byte[] content = SerializeCanonicalProject(project);
        if (content.Length > MaxProjectBytes)
            throw new ArgumentException($"Serialized project must not exceed {MaxProjectBytes} bytes.", nameof(project));

        string path = GetProjectFilePath(projectId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
            return ReadExistingProject(projectId, path, content);

        string tempPath = path + ".tmp_" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                CommitNewFile(tempPath, path);
                return CreateResult(projectId, path, content, created: true);
            }
            catch (IOException) when (File.Exists(path))
            {
                return ReadExistingProject(projectId, path, content);
            }
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    public IReadOnlyList<StoredEngineeringArtifact> GetArtifacts(string projectId, bool includeReviewBundles = true)
    {
        projectId = ValidateProjectId(projectId);
        string path = GetProjectFilePath(projectId);
        if (!File.Exists(path))
            return Array.Empty<StoredEngineeringArtifact>();

        byte[] content = ReadBounded(path);
        EnsureProjectIdentity(projectId, content);
        var artifacts = new List<StoredEngineeringArtifact> { CreateArtifact(projectId, path, content) };
        string reportDirectory = GetReportDirectoryPath(projectId);
        if (!Directory.Exists(reportDirectory))
            return artifacts;

        int maxReportArtifacts = MaxStoredArtifactsPerProject - 1;
        string[] reportPaths = Directory.EnumerateFiles(reportDirectory, "simulation-report-*", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(reportDirectory, "generated-*", SearchOption.TopDirectoryOnly))
            .Concat(Directory.EnumerateFiles(reportDirectory, "simulation-result-*", SearchOption.TopDirectoryOnly))
            .Concat(Directory.EnumerateFiles(reportDirectory, "simulation-preview-*", SearchOption.TopDirectoryOnly))
            .Concat(Directory.EnumerateFiles(reportDirectory, "repair-diff-*", SearchOption.TopDirectoryOnly))
            .Concat(includeReviewBundles ? Directory.EnumerateFiles(reportDirectory, "offline-review-bundle-*", SearchOption.TopDirectoryOnly) : Array.Empty<string>())
            .Where(reportPath => !Path.GetFileName(reportPath).Contains(".tmp_", StringComparison.Ordinal))
            .Take(maxReportArtifacts + 1)
            .ToArray();
        if (reportPaths.Length > maxReportArtifacts)
        {
            throw new EngineeringProjectStoreException(
                "E_ARTIFACT_BUDGET",
                $"A project may contain at most {MaxStoredArtifactsPerProject} stored artifacts.",
                "projectId");
        }

        foreach (string reportPath in reportPaths.OrderBy(reportPath => reportPath, StringComparer.Ordinal))
        {
            string fileName = Path.GetFileName(reportPath);
            if (fileName.StartsWith("repair-diff-", StringComparison.Ordinal))
            {
                artifacts.Add(ReadRepairDiffArtifact(projectId, reportPath));
                continue;
            }
            artifacts.Add(fileName.StartsWith("simulation-report-", StringComparison.Ordinal)
                ? ReadReportArtifact(projectId, reportPath)
                : fileName.StartsWith("simulation-result-", StringComparison.Ordinal)
                    ? ReadSimulationResultArtifact(projectId, reportPath)
                    : fileName.StartsWith("simulation-preview-", StringComparison.Ordinal)
                        ? ReadSimulationPreviewArtifact(projectId, reportPath)
                    : ReadGeneratedArtifact(projectId, reportPath));
        }

        return artifacts;
    }

    /// <summary>Publishes an exporter-created archive through the same job deadline/cancellation gate.</summary>
    public StoredEngineeringArtifact SaveOfflineReviewBundle(string projectId, EngineeringOfflineReviewBundle bundle)
    {
        projectId = ValidateProjectId(projectId);
        ArgumentNullException.ThrowIfNull(bundle);
        byte[] bytes = bundle.ZipBytes ?? throw new ArgumentException("ZIP bytes are required.", nameof(bundle));
        if (bytes.Length is 0 or > MaxReviewBundleBytes)
            throw new EngineeringProjectStoreException("E_ARTIFACT_SIZE", $"Review ZIP must contain 1..{MaxReviewBundleBytes} bytes.", "bundle");
        string sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(sha256, bundle.Sha256, StringComparison.Ordinal))
            throw new EngineeringProjectStoreException("E_ARTIFACT_CONTENT_INVALID", "Review ZIP hash does not match its bytes.", "bundle");
        string projectPath = GetProjectFilePath(projectId);
        if (!File.Exists(projectPath))
            throw new EngineeringProjectStoreException("E_PROJECT_NOT_FOUND", "Persist the source project before attaching a review ZIP.");
        EnsureProjectIdentity(projectId, ReadBounded(projectPath));
        string path = GetGeneratedFilePath(projectId, "offline-review-bundle-" + sha256, "zip");
        lock (_reportSync)
        {
            if (File.Exists(path)) return ReadGeneratedArtifact(projectId, path);
            if (GetArtifacts(projectId).Count >= MaxStoredArtifactsPerProject)
                throw new EngineeringProjectStoreException("E_ARTIFACT_BUDGET", $"A project may contain at most {MaxStoredArtifactsPerProject} stored artifacts.");
            string? temporaryPath = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                temporaryPath = path + ".tmp_" + Guid.NewGuid().ToString("N");
                using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                try { CommitNewFile(temporaryPath, path); }
                catch (IOException) when (File.Exists(path)) { return ReadGeneratedArtifact(projectId, path); }
                return ReadGeneratedArtifact(projectId, path);
            }
            catch (IOException ex)
            {
                throw new EngineeringProjectStoreException("E_ARTIFACT_WRITE", $"Review ZIP could not be persisted: {ex.Message}", "bundle");
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new EngineeringProjectStoreException("E_ARTIFACT_WRITE", $"Review ZIP could not be persisted: {ex.Message}", "bundle");
            }
            finally
            {
                if (temporaryPath is not null && File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
        }
    }

    public StoredEngineeringArtifact SaveSimulationReport(string projectId, string format, string content)
    {
        projectId = ValidateProjectId(projectId);
        ArgumentNullException.ThrowIfNull(content);

        string extension = format switch
        {
            "json" => "json",
            "markdown" => "md",
            "html" => "html",
            _ => throw new EngineeringProjectStoreException(
                "E_REPORT_FORMAT_UNSUPPORTED",
                "Only JSON, Markdown, and HTML simulation reports can be persisted.",
                "reportFormat")
        };

        byte[] bytes;
        try
        {
            bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetBytes(content);
        }
        catch (EncoderFallbackException ex)
        {
            throw new EngineeringProjectStoreException("E_ARTIFACT_CONTENT_INVALID", $"Report content is not valid Unicode: {ex.Message}", "simulationReport");
        }

        if (bytes.Length == 0 || bytes.Length > MaxReportBytes)
        {
            throw new EngineeringProjectStoreException(
                "E_ARTIFACT_SIZE",
                $"Simulation report must contain 1..{MaxReportBytes} UTF-8 bytes.",
                "simulationReport");
        }

        string projectPath = GetProjectFilePath(projectId);
        if (!File.Exists(projectPath))
            throw new EngineeringProjectStoreException("E_PROJECT_NOT_FOUND", $"Project '{projectId}' must be persisted before attaching a simulation report.");
        EnsureProjectIdentity(projectId, ReadBounded(projectPath));

        string sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string artifactId = $"simulation-report-{format}-{sha256}";
        string path = GetReportFilePath(projectId, artifactId, extension);
        lock (_reportSync)
        {
            if (File.Exists(path))
                return ReadReportArtifact(projectId, path);

            if (GetArtifacts(projectId).Count >= MaxStoredArtifactsPerProject)
            {
                throw new EngineeringProjectStoreException(
                    "E_ARTIFACT_BUDGET",
                    $"A project may contain at most {MaxStoredArtifactsPerProject} stored artifacts.",
                    "projectId");
            }

            string? tempPath = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                tempPath = path + ".tmp_" + Guid.NewGuid().ToString("N");
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }

                try
                {
                    CommitNewFile(tempPath, path);
                }
                catch (IOException) when (File.Exists(path))
                {
                    return ReadReportArtifact(projectId, path);
                }

                return ReadReportArtifact(projectId, path);
            }
            catch (IOException ex)
            {
                throw new EngineeringProjectStoreException("E_ARTIFACT_WRITE", $"Simulation report could not be persisted: {ex.Message}", "simulationReport");
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new EngineeringProjectStoreException("E_ARTIFACT_WRITE", $"Simulation report could not be persisted: {ex.Message}", "simulationReport");
            }
            finally
            {
                if (tempPath is not null && File.Exists(tempPath))
                    File.Delete(tempPath);
            }
        }
    }

    public StoredEngineeringArtifact SaveSimulationResult(string projectId, string content)
    {
        projectId = ValidateProjectId(projectId);
        ArgumentNullException.ThrowIfNull(content);
        try
        {
            using JsonDocument resultDocument = JsonDocument.Parse(content);
            if (resultDocument.RootElement.ValueKind != JsonValueKind.Object)
                throw new EngineeringProjectStoreException("E_ARTIFACT_CONTENT_INVALID", "Simulation result must be a JSON object.", "simulationResult");
        }
        catch (JsonException ex)
        {
            throw new EngineeringProjectStoreException("E_ARTIFACT_CONTENT_INVALID", $"Simulation result is invalid JSON: {ex.Message}", "simulationResult");
        }

        byte[] bytes;
        try
        {
            bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetBytes(content);
        }
        catch (EncoderFallbackException ex)
        {
            throw new EngineeringProjectStoreException("E_ARTIFACT_CONTENT_INVALID", $"Simulation result is not valid Unicode: {ex.Message}", "simulationResult");
        }

        if (bytes.Length == 0 || bytes.Length > MaxReportBytes)
            throw new EngineeringProjectStoreException("E_ARTIFACT_SIZE", $"Simulation result must contain 1..{MaxReportBytes} UTF-8 bytes.", "simulationResult");

        string projectPath = GetProjectFilePath(projectId);
        if (!File.Exists(projectPath))
            throw new EngineeringProjectStoreException("E_PROJECT_NOT_FOUND", $"Project '{projectId}' must be persisted before attaching a simulation result.");
        EnsureProjectIdentity(projectId, ReadBounded(projectPath));

        string sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string artifactId = $"simulation-result-json-{sha256}";
        string path = GetGeneratedFilePath(projectId, artifactId, "json");
        lock (_reportSync)
        {
            if (File.Exists(path))
                return ReadSimulationResultArtifact(projectId, path);

            if (GetArtifacts(projectId).Count >= MaxStoredArtifactsPerProject)
                throw new EngineeringProjectStoreException("E_ARTIFACT_BUDGET", $"A project may contain at most {MaxStoredArtifactsPerProject} stored artifacts.");

            string? tempPath = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                tempPath = path + ".tmp_" + Guid.NewGuid().ToString("N");
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }

                try
                {
                    CommitNewFile(tempPath, path);
                }
                catch (IOException) when (File.Exists(path))
                {
                    return ReadSimulationResultArtifact(projectId, path);
                }

                return ReadSimulationResultArtifact(projectId, path);
            }
            catch (IOException ex)
            {
                throw new EngineeringProjectStoreException("E_ARTIFACT_WRITE", $"Simulation result could not be persisted: {ex.Message}", "simulationResult");
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new EngineeringProjectStoreException("E_ARTIFACT_WRITE", $"Simulation result could not be persisted: {ex.Message}", "simulationResult");
            }
            finally
            {
                if (tempPath is not null && File.Exists(tempPath))
                    File.Delete(tempPath);
            }
        }
    }

    public StoredEngineeringArtifact SaveSimulationPreview(string projectId, string svg)
    {
        projectId = ValidateProjectId(projectId);
        ArgumentNullException.ThrowIfNull(svg);
        byte[] bytes;
        try
        {
            bytes = new UTF8Encoding(false, true).GetBytes(svg);
        }
        catch (EncoderFallbackException ex)
        {
            throw new EngineeringProjectStoreException("E_ARTIFACT_CONTENT_INVALID", $"SVG preview is not valid Unicode: {ex.Message}", "svgPreview");
        }

        if (bytes.Length == 0 || bytes.Length > MaxReportBytes)
            throw new EngineeringProjectStoreException("E_ARTIFACT_SIZE", $"SVG preview must contain 1..{MaxReportBytes} UTF-8 bytes.", "svgPreview");
        if (!svg.TrimStart().StartsWith("<svg", StringComparison.OrdinalIgnoreCase))
            throw new EngineeringProjectStoreException("E_ARTIFACT_CONTENT_INVALID", "SVG preview must start with an svg element.", "svgPreview");

        string projectPath = GetProjectFilePath(projectId);
        if (!File.Exists(projectPath))
            throw new EngineeringProjectStoreException("E_PROJECT_NOT_FOUND", $"Project '{projectId}' must be persisted before attaching an SVG preview.");
        EnsureProjectIdentity(projectId, ReadBounded(projectPath));

        string sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string artifactId = $"simulation-preview-svg-{sha256}";
        string path = GetGeneratedFilePath(projectId, artifactId, "svg");
        lock (_reportSync)
        {
            if (File.Exists(path))
                return ReadSimulationPreviewArtifact(projectId, path);
            if (GetArtifacts(projectId).Count >= MaxStoredArtifactsPerProject)
                throw new EngineeringProjectStoreException("E_ARTIFACT_BUDGET", $"A project may contain at most {MaxStoredArtifactsPerProject} stored artifacts.");

            string? tempPath = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                tempPath = path + ".tmp_" + Guid.NewGuid().ToString("N");
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                try { CommitNewFile(tempPath, path); }
                catch (IOException) when (File.Exists(path)) { return ReadSimulationPreviewArtifact(projectId, path); }
                return ReadSimulationPreviewArtifact(projectId, path);
            }
            catch (IOException ex)
            {
                throw new EngineeringProjectStoreException("E_ARTIFACT_WRITE", $"SVG preview could not be persisted: {ex.Message}", "svgPreview");
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new EngineeringProjectStoreException("E_ARTIFACT_WRITE", $"SVG preview could not be persisted: {ex.Message}", "svgPreview");
            }
            finally
            {
                if (tempPath is not null && File.Exists(tempPath)) File.Delete(tempPath);
            }
        }
    }

    public StoredEngineeringArtifact SaveGeneratedArtifact(EngineeringProject project, string format, string content)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(content);
        string projectId = ValidateProjectId(project.ProjectId);
        (string extension, string prefix) = format switch
        {
            "ladder" => ("json", "generated-ladder"),
            "st" => ("st", "generated-st"),
            "plcopen" => ("xml", "generated-plcopen"),
            _ => throw new EngineeringProjectStoreException("E_ARTIFACT_FORMAT_UNSUPPORTED", "Only generated Ladder IR JSON, Structured Text and offline PLCopen LD XML can be persisted.", "artifactFormat")
        };

        byte[] projectBytes = SerializeCanonicalProject(project);
        if (projectBytes.Length > MaxProjectBytes)
            throw new EngineeringProjectStoreException("E_PROJECT_SIZE", $"Serialized project must not exceed {MaxProjectBytes} bytes.");
        string projectPath = GetProjectFilePath(projectId);
        if (!File.Exists(projectPath))
            throw new EngineeringProjectStoreException("E_PROJECT_NOT_FOUND", $"Project '{projectId}' must be persisted before attaching generated artifacts.");
        byte[] storedProjectBytes = ReadBounded(projectPath);
        EnsureProjectIdentity(projectId, storedProjectBytes);
        if (!storedProjectBytes.AsSpan().SequenceEqual(projectBytes))
            throw new EngineeringProjectStoreException("E_PROJECT_CONFLICT", "Generated artifact project does not match the immutable persisted project.");

        byte[] bytes;
        try
        {
            bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetBytes(content);
        }
        catch (EncoderFallbackException ex)
        {
            throw new EngineeringProjectStoreException("E_ARTIFACT_CONTENT_INVALID", $"Generated content is not valid Unicode: {ex.Message}", "artifact");
        }

        if (bytes.Length == 0 || bytes.Length > MaxReportBytes)
            throw new EngineeringProjectStoreException("E_ARTIFACT_SIZE", $"Generated artifact must contain 1..{MaxReportBytes} UTF-8 bytes.", "artifact");

        string sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string artifactId = $"{prefix}-{sha256}";
        string path = GetGeneratedFilePath(projectId, artifactId, extension);
        lock (_reportSync)
        {
            if (File.Exists(path))
                return ReadGeneratedArtifact(projectId, path);

            if (GetArtifacts(projectId).Count >= MaxStoredArtifactsPerProject)
                throw new EngineeringProjectStoreException("E_ARTIFACT_BUDGET", $"A project may contain at most {MaxStoredArtifactsPerProject} stored artifacts.");

            string? tempPath = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                tempPath = path + ".tmp_" + Guid.NewGuid().ToString("N");
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }

                try
                {
                    CommitNewFile(tempPath, path);
                }
                catch (IOException) when (File.Exists(path))
                {
                    return ReadGeneratedArtifact(projectId, path);
                }

                return ReadGeneratedArtifact(projectId, path);
            }
            catch (IOException ex)
            {
                throw new EngineeringProjectStoreException("E_ARTIFACT_WRITE", $"Generated artifact could not be persisted: {ex.Message}", "artifact");
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new EngineeringProjectStoreException("E_ARTIFACT_WRITE", $"Generated artifact could not be persisted: {ex.Message}", "artifact");
            }
            finally
            {
                if (tempPath is not null && File.Exists(tempPath))
                    File.Delete(tempPath);
            }
        }
    }

    private PersistedEngineeringProject ReadExistingProject(string projectId, string path, byte[] requestedContent)
    {
        byte[] existing = ReadBounded(path);
        EnsureProjectIdentity(projectId, existing);
        if (!existing.AsSpan().SequenceEqual(requestedContent))
        {
            throw new EngineeringProjectStoreException(
                "E_PROJECT_CONFLICT",
                $"Project '{projectId}' already exists with different content; existing data was not overwritten.");
        }

        return CreateResult(projectId, path, existing, created: false);
    }

    private void EnsureProjectIdentity(string projectId, byte[] content)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("projectId", out JsonElement storedId)
                || storedId.ValueKind != JsonValueKind.String
                || !string.Equals(storedId.GetString(), projectId, StringComparison.Ordinal))
            {
                throw new EngineeringProjectStoreException(
                    "E_ARTIFACT_CORRUPT",
                    "Stored project artifact does not match its project identity.");
            }
        }
        catch (JsonException ex)
        {
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", $"Stored project artifact is invalid JSON: {ex.Message}");
        }
    }

    private static byte[] ReadBounded(string path)
        => ReadBounded(path, MaxProjectBytes, "Stored project artifact");

    private static byte[] ReadBounded(string path, int maxBytes, string description)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maxBytes)
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", $"{description} exceeds {maxBytes} bytes.");

        using var content = new MemoryStream((int)stream.Length);
        byte[] buffer = new byte[8192];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (content.Length + read > maxBytes)
                throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", $"{description} exceeds {maxBytes} bytes.");
            content.Write(buffer, 0, read);
        }

        return content.ToArray();
    }

    private static byte[] SerializeCanonicalProject(EngineeringProject project)
    {
        using JsonDocument document = JsonDocument.Parse(EngineeringJson.Serialize(project));
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
            WriteCanonical(writer, document.RootElement);
        return output.ToArray();
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty property in element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            case JsonValueKind.Null:
                writer.WriteNullValue();
                break;
            default:
                throw new InvalidOperationException($"Unsupported JSON value kind '{element.ValueKind}'.");
        }
    }

    private PersistedEngineeringProject CreateResult(string projectId, string path, byte[] content, bool created)
        => new(projectId, created, CreateArtifact(projectId, path, content));

    private StoredEngineeringArtifact CreateArtifact(string projectId, string path, byte[] content)
    {
        string directoryId = GetDirectoryId(projectId);
        string relativePath = Path.Combine("projects", directoryId, "project.json")
            .Replace(Path.DirectorySeparatorChar, '/');
        return new(
            ArtifactId: $"project-{directoryId[..16]}-model",
            Kind: "engineering-project-json",
            RelativePath: relativePath,
            Sha256: Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(),
            Size: content.LongLength,
            Persisted: true);
    }

    private StoredEngineeringArtifact ReadReportArtifact(string projectId, string path)
    {
        string fileName = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        (string format, string expectedExtension, string kind) = fileName.StartsWith("simulation-report-json-", StringComparison.Ordinal)
            ? ("json", ".json", "simulation-report-json")
            : fileName.StartsWith("simulation-report-markdown-", StringComparison.Ordinal)
                ? ("markdown", ".md", "simulation-report-markdown")
                : fileName.StartsWith("simulation-report-html-", StringComparison.Ordinal)
                    ? ("html", ".html", "simulation-report-html")
                    : throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored report artifact has an unknown format.", "artifacts");

        string expectedSha = fileName[("simulation-report-" + format + "-").Length..];
        if (!string.Equals(extension, expectedExtension, StringComparison.Ordinal)
            || expectedSha.Length != 64
            || expectedSha.Any(character => !Uri.IsHexDigit(character) || char.IsUpper(character)))
        {
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored report artifact path is invalid.", "artifacts");
        }

        byte[] content = ReadBounded(path, MaxReportBytes, "Stored simulation report");
        string actualSha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        if (!string.Equals(expectedSha, actualSha, StringComparison.Ordinal))
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored report content does not match its content-addressed path.", "artifacts");

        string directoryId = GetDirectoryId(projectId);
        string relativePath = Path.Combine("projects", directoryId, "artifacts", Path.GetFileName(path))
            .Replace(Path.DirectorySeparatorChar, '/');
        return new StoredEngineeringArtifact(
            ArtifactId: fileName,
            Kind: kind,
            RelativePath: relativePath,
            Sha256: actualSha,
            Size: content.LongLength,
            Persisted: true);
    }

    private StoredEngineeringArtifact ReadGeneratedArtifact(string projectId, string path)
    {
        string fileName = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        (string prefix, string expectedExtension, string kind) = fileName.StartsWith("generated-ladder-", StringComparison.Ordinal)
            ? ("generated-ladder-", ".json", "ladder-ir-json")
            : fileName.StartsWith("generated-st-", StringComparison.Ordinal)
                ? ("generated-st-", ".st", "structured-text")
            : fileName.StartsWith("generated-plcopen-", StringComparison.Ordinal)
                ? ("generated-plcopen-", ".xml", "plcopen-ld-xml")
                : fileName.StartsWith("offline-review-bundle-", StringComparison.Ordinal)
                    ? ("offline-review-bundle-", ".zip", "offline-review-bundle-zip")
                    : throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored generated artifact has an unknown format.", "artifacts");
        string expectedSha = fileName[prefix.Length..];
        if (!string.Equals(extension, expectedExtension, StringComparison.Ordinal)
            || expectedSha.Length != 64
            || expectedSha.Any(character => !Uri.IsHexDigit(character) || char.IsUpper(character)))
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored generated artifact path is invalid.", "artifacts");

        byte[] content = ReadBounded(path, MaxReportBytes, "Stored generated artifact");
        string actualSha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        if (!string.Equals(expectedSha, actualSha, StringComparison.Ordinal))
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored generated content does not match its content-addressed path.", "artifacts");

        string directoryId = GetDirectoryId(projectId);
        string relativePath = Path.Combine("projects", directoryId, "artifacts", Path.GetFileName(path))
            .Replace(Path.DirectorySeparatorChar, '/');
        return new StoredEngineeringArtifact(fileName, kind, relativePath, actualSha, content.LongLength, Persisted: true);
    }

    private StoredEngineeringArtifact ReadSimulationResultArtifact(string projectId, string path)
    {
        string fileName = Path.GetFileNameWithoutExtension(path);
        if (!fileName.StartsWith("simulation-result-json-", StringComparison.Ordinal)
            || !string.Equals(Path.GetExtension(path), ".json", StringComparison.Ordinal))
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored simulation result path is invalid.", "artifacts");
        string expectedSha = fileName["simulation-result-json-".Length..];
        if (expectedSha.Length != 64 || expectedSha.Any(character => !Uri.IsHexDigit(character) || char.IsUpper(character)))
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored simulation result hash in path is invalid.", "artifacts");

        byte[] content = ReadBounded(path, MaxReportBytes, "Stored simulation result");
        string actualSha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        if (!string.Equals(expectedSha, actualSha, StringComparison.Ordinal))
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored simulation result does not match its content-addressed path.", "artifacts");
        string directoryId = GetDirectoryId(projectId);
        string relativePath = Path.Combine("projects", directoryId, "artifacts", Path.GetFileName(path))
            .Replace(Path.DirectorySeparatorChar, '/');
        return new StoredEngineeringArtifact(fileName, "simulation-result-json", relativePath, actualSha, content.LongLength, Persisted: true);
    }

    private StoredEngineeringArtifact ReadSimulationPreviewArtifact(string projectId, string path)
    {
        string fileName = Path.GetFileNameWithoutExtension(path);
        if (!fileName.StartsWith("simulation-preview-svg-", StringComparison.Ordinal)
            || !string.Equals(Path.GetExtension(path), ".svg", StringComparison.Ordinal))
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored SVG preview path is invalid.", "artifacts");
        string expectedSha = fileName["simulation-preview-svg-".Length..];
        if (expectedSha.Length != 64 || expectedSha.Any(character => !Uri.IsHexDigit(character) || char.IsUpper(character)))
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored SVG preview hash in path is invalid.", "artifacts");
        byte[] content = ReadBounded(path, MaxReportBytes, "Stored SVG preview");
        string actualSha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        if (!string.Equals(expectedSha, actualSha, StringComparison.Ordinal))
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored SVG preview does not match its content-addressed path.", "artifacts");
        string directoryId = GetDirectoryId(projectId);
        string relativePath = Path.Combine("projects", directoryId, "artifacts", Path.GetFileName(path)).Replace(Path.DirectorySeparatorChar, '/');
        return new StoredEngineeringArtifact(fileName, "simulation-preview-svg", relativePath, actualSha, content.LongLength, Persisted: true);
    }

    private string GetReportDirectoryPath(string projectId)
    {
        string path = Path.GetFullPath(Path.Combine(_root, "projects", GetDirectoryId(projectId), "artifacts"));
        return ProjectWorkspaceManager.SanitizePath(path, _root);
    }

    private string GetReportFilePath(string projectId, string artifactId, string extension)
    {
        string path = Path.GetFullPath(Path.Combine(GetReportDirectoryPath(projectId), artifactId + "." + extension));
        return ProjectWorkspaceManager.SanitizePath(path, _root);
    }

    private string GetGeneratedFilePath(string projectId, string artifactId, string extension)
    {
        string path = Path.GetFullPath(Path.Combine(GetReportDirectoryPath(projectId), artifactId + "." + extension));
        return ProjectWorkspaceManager.SanitizePath(path, _root);
    }

    private string GetProjectFilePath(string projectId)
    {
        string path = Path.GetFullPath(Path.Combine(_root, "projects", GetDirectoryId(projectId), "project.json"));
        return ProjectWorkspaceManager.SanitizePath(path, _root);
    }

    private static string GetDirectoryId(string projectId)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(projectId))).ToLowerInvariant();

    private static string ValidateProjectId(string? projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId) || projectId.Length > MaxProjectIdChars)
            throw new ArgumentException($"Project id must contain 1..{MaxProjectIdChars} characters.", nameof(projectId));
        return projectId;
    }
}
