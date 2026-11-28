using System.Text;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Server.Governance;

namespace PlcMcp.Tests;

public sealed class EngineeringProjectArtifactStoreTests
{
    [Fact]
    public void SaveProject_EquivalentDictionaryOrdersAreIdempotent()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringProjectArtifactStore(root);
            PersistedEngineeringProject first = store.SaveProject(CreateProject(
                new Dictionary<string, string> { ["zeta"] = "last", ["alpha"] = "first" },
                new Dictionary<string, string> { ["portZ"] = "z", ["portA"] = "a" }));
            PersistedEngineeringProject reordered = store.SaveProject(CreateProject(
                new Dictionary<string, string> { ["alpha"] = "first", ["zeta"] = "last" },
                new Dictionary<string, string> { ["portA"] = "a", ["portZ"] = "z" }));

            Assert.True(first.Created);
            Assert.False(reordered.Created);
            Assert.Equal(first.Artifact.Sha256, reordered.Artifact.Sha256);
            Assert.Equal(first.Artifact.Size, reordered.Artifact.Size);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"not-a-project\"")]
    [InlineData("{invalid-json")]
    public void GetArtifacts_NonObjectOrMalformedContentReturnsCorruption(string corruptJson)
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringProjectArtifactStore(root);
            PersistedEngineeringProject saved = store.SaveProject(CreateProject());
            string path = Path.Combine(root, saved.Artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllBytes(path, Encoding.UTF8.GetBytes(corruptJson));

            EngineeringProjectStoreException exception = Assert.Throws<EngineeringProjectStoreException>(() => store.GetArtifacts("project-1"));

            Assert.Equal("E_ARTIFACT_CORRUPT", exception.Code);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void GetArtifacts_OversizedStoredFileReturnsCorruption()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringProjectArtifactStore(root);
            PersistedEngineeringProject saved = store.SaveProject(CreateProject());
            string path = Path.Combine(root, saved.Artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                stream.SetLength(EngineeringProjectArtifactStore.MaxProjectBytes + 1L);

            EngineeringProjectStoreException exception = Assert.Throws<EngineeringProjectStoreException>(() => store.GetArtifacts("project-1"));

            Assert.Equal("E_ARTIFACT_CORRUPT", exception.Code);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task SaveProject_ConcurrentSameContentCreatesOneArtifact()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringProjectArtifactStore(root);
            EngineeringProject project = CreateProject();
            PersistedEngineeringProject[] results = await Task.WhenAll(Enumerable.Range(0, 8)
                .Select(_ => Task.Run(() => store.SaveProject(project))));

            Assert.Single(results, result => result.Created);
            Assert.All(results, result => Assert.Equal(results[0].Artifact.Sha256, result.Artifact.Sha256));
            Assert.Single(Directory.EnumerateFiles(Path.Combine(root, "projects"), "project.json", SearchOption.AllDirectories));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void SaveSimulationReport_IsContentAddressedIdempotentAndDetectsTampering()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringProjectArtifactStore(root);
            store.SaveProject(CreateProject());

            StoredEngineeringArtifact first = store.SaveSimulationReport("project-1", "markdown", "# Report\nPASSED");
            StoredEngineeringArtifact duplicate = store.SaveSimulationReport("project-1", "markdown", "# Report\nPASSED");

            Assert.Equal(first.ArtifactId, duplicate.ArtifactId);
            Assert.Equal(first.Sha256, duplicate.Sha256);
            Assert.Equal("simulation-report-markdown", first.Kind);
            Assert.Equal(2, store.GetArtifacts("project-1").Count);

            string path = Path.Combine(root, first.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllText(path, "tampered");
            EngineeringProjectStoreException exception = Assert.Throws<EngineeringProjectStoreException>(() => store.GetArtifacts("project-1"));
            Assert.Equal("E_ARTIFACT_CORRUPT", exception.Code);
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public void SaveSimulationReport_RejectsMissingProjectWithoutCreatingArtifactFiles()
    {
        string root = CreateTempRoot();
        try
        {
            var store = new EngineeringProjectArtifactStore(root);

            EngineeringProjectStoreException exception = Assert.Throws<EngineeringProjectStoreException>(
                () => store.SaveSimulationReport("missing-project", "json", "{}"));

            Assert.Equal("E_PROJECT_NOT_FOUND", exception.Code);
            Assert.False(Directory.Exists(Path.Combine(root, "projects")));
        }
        finally
        {
            DeleteTempRoot(root);
        }
    }

    private static EngineeringProject CreateProject(
        IReadOnlyDictionary<string, string>? projectExtensions = null,
        IReadOnlyDictionary<string, string>? variableMappings = null)
        => new()
        {
            SchemaVersion = "1.0",
            ProjectId = "project-1",
            Name = "Project",
            VendorExtensions = projectExtensions ?? new Dictionary<string, string>(),
            Variables = new[]
            {
                new EngineeringVariable
                {
                    Symbol = "Run",
                    DataType = PlcDataType.Bool,
                    VendorMapping = variableMappings ?? new Dictionary<string, string>()
                }
            }
        };

    private static string CreateTempRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_project_store_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteTempRoot(string root)
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
