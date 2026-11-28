using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Workspace;

namespace PlcMcp.Server.Governance;

public sealed record StoredEngineeringArtifactContent(StoredEngineeringArtifact Artifact, byte[] Content);

/// <summary>The model, bytes and hash all describe the same bounded file read.</summary>
public sealed record StoredEngineeringProjectSnapshot(
    EngineeringProject Project, StoredEngineeringArtifact Artifact, byte[] Content);

public sealed partial class EngineeringProjectArtifactStore
{
    private static readonly JsonSerializerOptions StoredProjectOptions = new(EngineeringJson.Options)
    {
        MaxDepth = 64,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public EngineeringProject ReadProject(string projectId) => ReadProjectSnapshot(projectId).Project;

    public StoredEngineeringProjectSnapshot ReadProjectSnapshot(string projectId)
    {
        projectId = ValidateProjectId(projectId);
        string path = GetProjectFilePath(projectId);
        byte[] bytes = ReadControlledFile(path, MaxProjectBytes, "E_PROJECT_NOT_FOUND");
        EnsureProjectIdentity(projectId, bytes);
        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 });
            if (!EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Project, document.RootElement).Passed)
                throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored project does not satisfy the project schema.");
            EngineeringProject project = JsonSerializer.Deserialize<EngineeringProject>(bytes, StoredProjectOptions)
                ?? throw new JsonException();
            return new(project, CreateArtifact(projectId, path, bytes), bytes);
        }
        catch (JsonException)
        {
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored project cannot be decoded as a project model.");
        }
    }

    /// <summary>Reads only a known artifact ID in the named project's controlled directory.</summary>
    public StoredEngineeringArtifactContent ReadArtifact(string projectId, string artifactId, string? expectedKind = null)
    {
        projectId = ValidateProjectId(projectId);
        if (string.IsNullOrWhiteSpace(artifactId) || artifactId.Length > 128
            || artifactId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new EngineeringProjectStoreException("E_ARTIFACT_ID_INVALID", "A bounded artifact ID is required; paths are not accepted.", "programArtifactId");

        string projectArtifactId = $"project-{GetDirectoryId(projectId)[..16]}-model";
        if (string.Equals(artifactId, projectArtifactId, StringComparison.Ordinal))
        {
            CheckExpectedKind(expectedKind, "engineering-project-json");
            StoredEngineeringProjectSnapshot snapshot = ReadProjectSnapshot(projectId);
            return new(snapshot.Artifact, snapshot.Content);
        }

        (string Prefix, string Extension, string Kind)[] allowed =
        [
            ("generated-ladder-", "json", "ladder-ir-json"),
            ("generated-st-", "st", "structured-text"),
            ("generated-plcopen-", "xml", "plcopen-ld-xml"),
            ("repair-diff-", "json", "repair-diff-json"),
            ("simulation-result-json-", "json", "simulation-result-json"),
            ("simulation-preview-svg-", "svg", "simulation-preview-svg"),
            ("simulation-report-json-", "json", "simulation-report-json"),
            ("simulation-report-markdown-", "md", "simulation-report-markdown"),
            ("simulation-report-html-", "html", "simulation-report-html"),
            ("offline-review-bundle-", "zip", "offline-review-bundle-zip")
        ];
        var format = allowed.FirstOrDefault(value => artifactId.StartsWith(value.Prefix, StringComparison.Ordinal));
        if (format.Prefix is null)
            throw new EngineeringProjectStoreException("E_ARTIFACT_ID_INVALID", "Artifact ID has an unsupported format.", "programArtifactId");
        string expectedSha = artifactId[format.Prefix.Length..];
        if (expectedSha.Length != 64 || expectedSha.Any(c => !char.IsAsciiHexDigit(c) || char.IsUpper(c)))
            throw new EngineeringProjectStoreException("E_ARTIFACT_ID_INVALID", "Artifact ID must contain its lowercase SHA-256.", "programArtifactId");
        CheckExpectedKind(expectedKind, format.Kind);

        // The source must exist and be readable. An ID from another project never falls back to a global lookup.
        _ = ReadProjectSnapshot(projectId);
        string path = GetGeneratedFilePath(projectId, artifactId, format.Extension);
        byte[] bytes = ReadControlledFile(path, format.Kind == "repair-diff-json" ? MaxDiffArtifactBytes : MaxReportBytes, "E_ARTIFACT_NOT_FOUND");
        string actualSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(actualSha, expectedSha, StringComparison.Ordinal))
            throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Artifact bytes do not match the content-addressed ID.", "programArtifactId");
        string relativePath = Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/');
        return new(new(artifactId, format.Kind, relativePath, actualSha, bytes.LongLength, true), bytes);
    }

    private static void CheckExpectedKind(string? expectedKind, string actualKind)
    {
        if (expectedKind is not null && !string.Equals(expectedKind, actualKind, StringComparison.Ordinal))
            throw new EngineeringProjectStoreException("E_ARTIFACT_KIND", "The artifact is not of the required kind.", "programArtifactId");
    }

    private byte[] ReadControlledFile(string path, int maxBytes, string missingCode)
    {
        try
        {
            ProjectWorkspaceManager.SanitizePath(path, _root);
            RejectArtifactLinks(path);
            byte[] bytes = ReadBounded(path, maxBytes, "Stored artifact");
            RejectArtifactLinks(path);
            if (bytes.Length == 0)
                throw new EngineeringProjectStoreException("E_ARTIFACT_CORRUPT", "Stored artifact must not be empty.");
            return bytes;
        }
        catch (FileNotFoundException)
        {
            throw new EngineeringProjectStoreException(missingCode, "The requested stored artifact does not exist.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new EngineeringProjectStoreException(missingCode, "The requested stored artifact does not exist.");
        }
        catch (IOException)
        {
            throw new EngineeringProjectStoreException("E_ARTIFACT_READ", "The stored artifact could not be read.");
        }
        catch (UnauthorizedAccessException)
        {
            throw new EngineeringProjectStoreException("E_ARTIFACT_PATH", "The stored artifact path is not accessible.");
        }
    }

    private static void RejectArtifactLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new EngineeringProjectStoreException("E_ARTIFACT_PATH", "Artifact paths must not contain symbolic links or reparse points.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
