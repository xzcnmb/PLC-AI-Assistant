using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using PlcMcp.Adapters;
using PlcMcp.Engineering.Domain;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

public sealed class EngineeringOfflineReviewBundleMcpTests
{
    [Fact]
    public async Task Export_tool_persists_real_zip_with_hash_and_lists_it_without_recursively_packing_it()
    {
        string root = TempRoot();
        try
        {
            var governance = new ServerGovernanceServices(root);
            await using var router = new McpToolRouter(DefaultPlcComposition.Create(), governance);
            await using var server = new TestServer(router);
            await server.CallAsync("plc_engineering_create_project", new { payload = "{\"schemaVersion\":\"1.0\",\"projectId\":\"review\",\"name\":\"Review\"}" });
            var request = new { payload = "{\"packageKind\":\"offline_review_bundle\",\"projectId\":\"review\",\"artifactIds\":[]}" };
            JsonElement result = await server.CallAsync("plc_engineering_export", request);
            Assert.Equal("exported", result.GetProperty("status").GetString());
            Assert.False(result.GetProperty("isVendorNativePackage").GetBoolean());
            Assert.Equal("not_run", result.GetProperty("vendorCompile").GetProperty("status").GetString());
            var audit = await governance.Audit.ReadAllAsync();
            Assert.Equal(4, audit.Count);
            Assert.Equal("engineering_operation_completed", audit[^1].EventType);
            using (var auditDetails = JsonDocument.Parse(audit[^1].DetailsJson))
            {
                Assert.Equal("plc_engineering_export", auditDetails.RootElement.GetProperty("operation").GetString());
                Assert.Equal("exported", auditDetails.RootElement.GetProperty("status").GetString());
                Assert.Equal(64, auditDetails.RootElement.GetProperty("outputSha256").GetString()!.Length);
            }
            Assert.True((await governance.Audit.VerifyChainAsync()).IsValid);
            var artifact = result.GetProperty("artifact");
            string path = Path.Combine(root, "engineering-projects", artifact.GetProperty("relativePath").GetString()!.Replace('/', Path.DirectorySeparatorChar));
            byte[] zipBytes = File.ReadAllBytes(path);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant(), artifact.GetProperty("sha256").GetString());
            using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
            using var manifest = JsonDocument.Parse(zip.GetEntry("manifest.json")!.Open());
            Assert.False(manifest.RootElement.GetProperty("isVendorNativePackage").GetBoolean());
            Assert.Equal(2, zip.Entries.Count);
            JsonElement repeated = await server.CallAsync("plc_engineering_export", request);
            Assert.Equal(artifact.GetProperty("sha256").GetString(), repeated.GetProperty("artifact").GetProperty("sha256").GetString());
            JsonElement catalog = await server.CallAsync("plc_engineering_get_artifacts", new { projectId = "review" });
            Assert.Contains(catalog.GetProperty("artifacts").EnumerateArray(), a => a.GetProperty("kind").GetString() == "offline-review-bundle-zip");
            string selectedZip = JsonSerializer.Serialize(new { packageKind = "offline_review_bundle", projectId = "review", artifactIds = new[] { artifact.GetProperty("artifactId").GetString() } });
            JsonElement rejected = await server.CallAsync("plc_engineering_export", new { payload = selectedZip });
            Assert.Equal("not_exported", rejected.GetProperty("status").GetString());
            File.WriteAllText(path, "corrupt");
            Assert.Equal("E_ARTIFACT_CORRUPT", Assert.Throws<EngineeringProjectStoreException>(() => governance.EngineeringProjects.GetArtifacts("review")).Code);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("{\"packageKind\":\"offline_review_bundle\",\"projectId\":\"missing\",\"artifactIds\":[]}")]
    [InlineData("{\"packageKind\":\"offline_review_bundle\",\"projectId\":\"missing\",\"artifactIds\":[],\"path\":\"C:/private\"}")]
    [InlineData("{\"packageKind\":\"offline_review_bundle\",\"projectId\":\"missing\",\"artifactIds\":[\"../secret\"]}")]
    public async Task Invalid_export_creates_no_project_or_archive(string payload)
    {
        string root = TempRoot();
        try
        {
            await using var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root));
            await using var server = new TestServer(router);
            JsonElement result = await server.CallAsync("plc_engineering_export", new { payload });
            Assert.Equal("not_exported", result.GetProperty("status").GetString());
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "engineering-projects"), "*", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Archive_publication_obeys_commit_gate_and_removes_temporary_files()
    {
        string root = TempRoot();
        try
        {
            var store = new EngineeringProjectArtifactStore(root);
            store.SaveProject(new EngineeringProject { ProjectId = "review", Name = "Review" });
            var bundle = new EngineeringOfflineReviewBundleExporter(store, root).Export("review", Array.Empty<string>());
            using (store.BeginCommitScope((_, _) => throw new OperationCanceledException()))
                Assert.Throws<OperationCanceledException>(() => store.SaveOfflineReviewBundle("review", bundle));
            Assert.Single(store.GetArtifacts("review"));
            Assert.Empty(Directory.EnumerateFiles(root, "*.tmp_*", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(root, "*.zip", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    // Repeated packageKind: the last occurrence is what dispatch and the bound model both see, so the value
    // written first would be silently ignored. One payload naming two package kinds is refused as ambiguous.
    [InlineData("{\"packageKind\":\"offline_review_bundle\",\"projectId\":\"review\",\"artifactIds\":[],\"packageKind\":\"plcopen_ld_xml\"}")]
    [InlineData("{\"packageKind\":\"plcopen_ld_xml\",\"projectId\":\"review\",\"artifactIds\":[],\"packageKind\":\"offline_review_bundle\"}")]
    // Repeated request members: the later value would silently replace the one written first.
    [InlineData("{\"packageKind\":\"offline_review_bundle\",\"projectId\":\"review\",\"artifactIds\":[],\"artifactIds\":[\"generated-ladder-aaaa\"]}")]
    [InlineData("{\"packageKind\":\"offline_review_bundle\",\"projectId\":\"review\",\"artifactIds\":[],\"projectId\":\"other\"}")]
    public async Task Duplicate_envelope_fields_are_rejected_before_any_dispatch(string payload)
    {
        string root = TempRoot();
        try
        {
            await using var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root));
            await using var server = new TestServer(router);
            await server.CallAsync("plc_engineering_create_project",
                new { payload = "{\"schemaVersion\":\"1.0\",\"projectId\":\"review\",\"name\":\"Review\"}" });

            JsonElement result = await server.CallAsync("plc_engineering_export", new { payload });

            Assert.Equal("not_exported", result.GetProperty("status").GetString());
            Assert.Equal("E_BUNDLE_REQUEST", FirstCode(result));
            // Nothing was published under either package kind.
            Assert.DoesNotContain(".zip", Directory.EnumerateFiles(Path.Combine(root, "engineering-projects"), "*", SearchOption.AllDirectories)
                .Select(path => Path.GetExtension(path)), StringComparer.Ordinal);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "engineering-projects"), "*.xml", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task A_unique_envelope_still_exports_so_the_rejection_is_not_overbroad()
    {
        string root = TempRoot();
        try
        {
            await using var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root));
            await using var server = new TestServer(router);
            await server.CallAsync("plc_engineering_create_project",
                new { payload = "{\"schemaVersion\":\"1.0\",\"projectId\":\"review\",\"name\":\"Review\"}" });

            JsonElement result = await server.CallAsync("plc_engineering_export",
                new { payload = "{\"packageKind\":\"offline_review_bundle\",\"projectId\":\"review\",\"artifactIds\":[]}" });

            Assert.Equal("exported", result.GetProperty("status").GetString());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Duplicate_payload_argument_cannot_select_a_different_package()
    {
        string root = TempRoot();
        try
        {
            var governance = new ServerGovernanceServices(root);
            await using var router = new McpToolRouter(DefaultPlcComposition.Create(), governance);
            var server = new McpServer(router);
            string bundle = "{\"packageKind\":\"offline_review_bundle\",\"projectId\":\"review\",\"artifactIds\":[]}";
            string plcopen = "{\"packageKind\":\"plcopen_ld_xml\",\"projectId\":\"review\",\"programArtifactId\":\"generated-ladder-aaaa\"}";

            // Parsing preserves both keys and a name lookup resolves to the last one, so the second payload
            // would silently displace the first. Repeated argument names are refused, not resolved by order.
            JsonElement result = await CallRawAsync(server, "plc_engineering_export",
                $"{{\"payload\":{JsonSerializer.Serialize(bundle)},\"payload\":{JsonSerializer.Serialize(plcopen)}}}");

            Assert.Equal("not_exported", result.GetProperty("status").GetString());
            Assert.Equal("E_WORKFLOW_PAYLOAD_REQUIRED", FirstCode(result));
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "engineering-projects"), "*", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(root, true); }
    }

    private static string FirstCode(JsonElement response)
        => response.GetProperty("diagnostics").EnumerateArray().First().GetProperty("code").GetString()!;

    private static async Task<JsonElement> CallRawAsync(McpServer server, string tool, string argumentsJson)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        await server.ProcessLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\""
            + tool + "\",\"arguments\":" + argumentsJson + "}}", output, error);
        using JsonDocument document = JsonDocument.Parse(output.ToString());
        return document.RootElement.GetProperty("result").Clone();
    }

    private sealed class TestServer(McpToolRouter router) : IAsyncDisposable
    {
        private readonly McpServer _server = new(router);
        public async Task<JsonElement> CallAsync(string tool, object arguments)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            string request = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments }
            });
            await _server.ProcessLineAsync(request, output, error);
            using var document = JsonDocument.Parse(output.ToString());
            return document.RootElement.GetProperty("result").Clone();
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static string TempRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_bundle_mcp_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}
