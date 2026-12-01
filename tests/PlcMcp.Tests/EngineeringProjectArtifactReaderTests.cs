using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlcMcp.Engineering.Domain;
using PlcMcp.Server.Governance;

namespace PlcMcp.Tests;

public sealed class EngineeringProjectArtifactReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "plcmcp-reader-" + Guid.NewGuid().ToString("N"));
    private readonly EngineeringProjectArtifactStore _store;
    private readonly EngineeringProject _project = new() { ProjectId = "read-project", Name = "Read project" };

    public EngineeringProjectArtifactReaderTests()
    {
        _store = new(_root);
        _store.SaveProject(_project);
    }

    [Fact]
    public void ProjectSnapshot_ModelContentAndDescriptorDescribeSameFile()
    {
        StoredEngineeringProjectSnapshot snapshot = _store.ReadProjectSnapshot(_project.ProjectId);
        Assert.Equal(_project.ProjectId, snapshot.Project.ProjectId);
        Assert.Equal(Hash(snapshot.Content), snapshot.Artifact.Sha256);
        Assert.Equal(snapshot.Content.LongLength, snapshot.Artifact.Size);
        using var document = JsonDocument.Parse(snapshot.Content);
        Assert.Equal(snapshot.Project.ProjectId, document.RootElement.GetProperty("projectId").GetString());
        StoredEngineeringArtifactContent content = _store.ReadArtifact(_project.ProjectId, snapshot.Artifact.ArtifactId, "engineering-project-json");
        Assert.Equal(snapshot.Content, content.Content);
    }

    [Fact]
    public void ReadArtifact_ContentAddressedFileIsReturnedWithVerifiedHash()
    {
        StoredEngineeringArtifact artifact = _store.SaveGeneratedArtifact(_project, "ladder", "{\"schemaVersion\":\"1.0\",\"programId\":\"Main\",\"networks\":[]}");
        StoredEngineeringArtifactContent content = _store.ReadArtifact(_project.ProjectId, artifact.ArtifactId, "ladder-ir-json");
        Assert.Equal(artifact, content.Artifact);
        Assert.Equal(artifact.Sha256, Hash(content.Content));
    }

    [Fact]
    public void ReadArtifact_TamperedBytesAreRejected()
    {
        StoredEngineeringArtifact artifact = _store.SaveGeneratedArtifact(_project, "ladder", "original");
        File.WriteAllText(Path.Combine(_root, artifact.RelativePath), "tampered");
        AssertCode("E_ARTIFACT_CORRUPT", () => _store.ReadArtifact(_project.ProjectId, artifact.ArtifactId));
    }

    [Fact]
    public void ReadArtifact_CannotReadOtherProjectsArtifact()
    {
        StoredEngineeringArtifact artifact = _store.SaveGeneratedArtifact(_project, "st", "PROGRAM Main\nEND_PROGRAM");
        _store.SaveProject(new EngineeringProject { ProjectId = "other", Name = "Other" });
        AssertCode("E_ARTIFACT_NOT_FOUND", () => _store.ReadArtifact("other", artifact.ArtifactId));
    }

    [Fact]
    public void ReadArtifact_KindCannotBeSubstituted()
    {
        StoredEngineeringArtifact artifact = _store.SaveGeneratedArtifact(_project, "st", "PROGRAM Main\nEND_PROGRAM");
        AssertCode("E_ARTIFACT_KIND", () => _store.ReadArtifact(_project.ProjectId, artifact.ArtifactId, "ladder-ir-json"));
    }

    [Theory]
    [InlineData("../project.json")]
    [InlineData("C:\\project.json")]
    [InlineData("generated-ladder-abc")]
    [InlineData("generated-ladder-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("generated-ladder-0000000000000000000000000000000000000000000000000000000000000000.json")]
    [InlineData("project-other-model")]
    public void ReadArtifact_RejectsPathsAndMalformedIds(string id)
        => AssertCode("E_ARTIFACT_ID_INVALID", () => _store.ReadArtifact(_project.ProjectId, id));

    [Fact]
    public void ReadProjectSnapshot_UnknownFieldsAndIdentityChangesAreRejected()
    {
        StoredEngineeringProjectSnapshot snapshot = _store.ReadProjectSnapshot(_project.ProjectId);
        string path = Path.Combine(_root, snapshot.Artifact.RelativePath);
        File.WriteAllText(path, Encoding.UTF8.GetString(snapshot.Content).Replace("\"name\":", "\"unexpected\":1,\"name\":", StringComparison.Ordinal));
        AssertCode("E_ARTIFACT_CORRUPT", () => _store.ReadProjectSnapshot(_project.ProjectId));
        File.WriteAllText(path, "{\"projectId\":\"changed\"}");
        AssertCode("E_ARTIFACT_CORRUPT", () => _store.ReadProjectSnapshot(_project.ProjectId));
    }

    [Fact]
    public void ReadArtifact_RejectsOversizedContentBeforeHashing()
    {
        StoredEngineeringArtifact artifact = _store.SaveGeneratedArtifact(_project, "st", "ST");
        using (var stream = new FileStream(Path.Combine(_root, artifact.RelativePath), FileMode.Create))
            stream.SetLength(EngineeringProjectArtifactStore.MaxReportBytes + 1L);
        AssertCode("E_ARTIFACT_CORRUPT", () => _store.ReadArtifact(_project.ProjectId, artifact.ArtifactId));
    }

    [Fact]
    public void ReadArtifact_RejectsSymlinkEvenWhenHashMatches()
    {
        StoredEngineeringArtifact artifact = _store.SaveGeneratedArtifact(_project, "st", "PROGRAM Main\nEND_PROGRAM");
        string path = Path.GetFullPath(Path.Combine(_root, artifact.RelativePath));
        string outside = Path.Combine(_root, "source.st");
        File.Move(path, outside);
        File.CreateSymbolicLink(path, outside);
        AssertCode("E_ARTIFACT_PATH", () => _store.ReadArtifact(_project.ProjectId, artifact.ArtifactId));
    }

    [Fact]
    public void ReadProjectSnapshot_MissingProjectIsStructured()
        => AssertCode("E_PROJECT_NOT_FOUND", () => _store.ReadProjectSnapshot("missing"));

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static void AssertCode(string expected, Action action)
        => Assert.Equal(expected, Assert.Throws<EngineeringProjectStoreException>(action).Code);

    public void Dispose() => Directory.Delete(_root, true);
}
