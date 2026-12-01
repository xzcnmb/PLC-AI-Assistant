using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PlcMcp.Adapters;
using PlcMcp.Engineering.Inovance;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

/// <summary>
/// MCP wiring tests for the optional InoVance offline reuse tools
/// (docs/inovance-reuse-contracts.md §MCP 接线). They only exercise the router contract:
/// discovery, policy annotations, argument hygiene and the job indirection. No test starts a
/// native IDE, spawns a Python wrapper or contacts a PLC; the only backend call performed is the
/// read-only 'doctor' job, which inspects files.
/// </summary>
public sealed class InovanceReuseMcpTests : IDisposable
{
    private const string Submit = "plc_inovance_submit";
    private const string GetJob = "plc_inovance_get_job";
    private const string CancelJob = "plc_inovance_cancel_job";
    private const string ListJobs = "plc_inovance_list_jobs";

    private static readonly string[] ExpectedTools = { Submit, GetJob, CancelJob, ListJobs };

    private readonly string _root;
    private readonly string _workspace;
    private readonly string _state;
    private readonly string _python;
    private readonly string _autoShopWorker;
    private readonly string _autoShopProfile;
    private readonly string _autoShopInstall;
    private readonly string _inoProShopExe;
    private readonly string _inoProShopDriver;

    public InovanceReuseMcpTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "PlcMcp_InovanceReuseMcp_" + Guid.NewGuid().ToString("N"));
        _workspace = Path.Combine(_root, "workspace");
        _state = Path.Combine(_root, "state");
        _autoShopInstall = Path.Combine(_root, "autoshop-install");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_state);
        Directory.CreateDirectory(_autoShopInstall);

        _python = Path.Combine(_root, "python.exe");
        File.WriteAllBytes(_python, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });

        _autoShopWorker = Path.Combine(_root, "autoshop_worker.py");
        File.WriteAllText(_autoShopWorker, "# stub wrapper; never executed by these tests\n");

        _autoShopProfile = Path.Combine(_root, "autoshop-profile.json");
        File.WriteAllText(_autoShopProfile, "{}\n");

        _inoProShopExe = Path.Combine(_root, "InoProShop.exe");
        File.WriteAllBytes(_inoProShopExe, new byte[] { 0x4D, 0x5A, 0x90, 0x01 });

        _inoProShopDriver = Path.Combine(_root, "offline_driver.py");
        File.WriteAllText(_inoProShopDriver, "# stub driver; never executed by these tests\n");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup
        }
    }

    /// <summary>
    /// Explicit local-only configuration that satisfies InovanceReuseConfigurationFile.Validate
    /// (separate workspace/state roots, both backends complete, bounded timeout/output).
    /// </summary>
    private ReuseConfiguration CreateConfiguration() => new()
    {
        WorkspaceRoot = _workspace,
        StateRoot = _state,
        PythonExecutablePath = _python,
        AutoShopWorkerPath = _autoShopWorker,
        AutoShopProfilePath = _autoShopProfile,
        AutoShopInstallDirectory = _autoShopInstall,
        InoProShopExecutablePath = _inoProShopExe,
        InoProShopProfile = "plcmcp-test-profile",
        InoProShopVersion = "4.0.0.0-test",
        InoProShopDriverPath = _inoProShopDriver,
        InoProShopDriverSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_inoProShopDriver))).ToLowerInvariant(),
        EnableOfflineBuild = false,
        TimeoutSeconds = 5,
        MaxOutputBytes = 64 * 1024
    };

    private McpToolRouter CreateConfiguredRouter()
    {
        var governance = new ServerGovernanceServices(_root, inovanceReuseConfiguration: CreateConfiguration());
        Assert.NotNull(governance.InovanceReuse);
        return new McpToolRouter(DefaultPlcComposition.Create(), governance);
    }

    private static async Task<JsonObject> CallAsync(McpToolRouter router, string tool, string argumentsJson)
    {
        using var document = JsonDocument.Parse(argumentsJson);
        object raw = await router.CallToolAsync(tool, document.RootElement, CancellationToken.None);
        return Assert.IsType<JsonObject>(raw);
    }

    private static bool IsError(JsonObject result) => result["isError"]!.GetValue<bool>();

    private static string ErrorText(JsonObject result) =>
        result["error"]?.GetValue<string>() ?? result["content"]?.AsArray()[0]?["text"]?.GetValue<string>() ?? string.Empty;

    [Fact]
    public async Task DefaultGovernance_DoesNotExposeAnyInovanceReuseTool()
    {
        var governance = new ServerGovernanceServices(_root);
        var router = new McpToolRouter(DefaultPlcComposition.Create(), governance);

        Assert.Null(governance.InovanceReuse);
        Assert.DoesNotContain(router.ToolDescriptors, t => t.Name.StartsWith("plc_inovance_", StringComparison.Ordinal));

        // Not registered means the call fails as an unknown tool, not as a half-wired feature.
        JsonObject submit = await CallAsync(router, Submit, """{"backend":"autoshop-h3u","operation":"doctor"}""");
        Assert.True(IsError(submit));
        Assert.Contains("Unknown tool", ErrorText(submit));
    }

    [Fact]
    public void ConfiguredGovernance_RegistersExactlyFourTools_WithOfflinePolicyAnnotations()
    {
        McpToolRouter router = CreateConfiguredRouter();

        var reuseTools = router.ToolDescriptors
            .Where(t => t.Name.StartsWith("plc_inovance_", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(ExpectedTools.Length, reuseTools.Length);
        foreach (string name in ExpectedTools)
        {
            Assert.Contains(reuseTools, t => t.Name == name);
        }

        var submit = reuseTools.Single(t => t.Name == Submit);
        Assert.False(submit.ReadOnly);
        Assert.False(submit.Destructive);

        var cancel = reuseTools.Single(t => t.Name == CancelJob);
        Assert.False(cancel.ReadOnly);
        Assert.False(cancel.Destructive);

        // Read-only tools must never claim a write/PLC side effect.
        Assert.True(reuseTools.Single(t => t.Name == GetJob).ReadOnly);
        Assert.True(reuseTools.Single(t => t.Name == ListJobs).ReadOnly);
        Assert.All(reuseTools, t => Assert.False(t.Destructive));

        // The descriptions must state the real constraints (native IDE is version/fingerprint/evidence
        // gated and nothing is hardware-verified) instead of advertising a supported download path.
        string submitText = submit.Description;
        Assert.Contains("version", submitText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fingerprint", submitText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("physical", submitText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never waits", submitText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("plc_download", submitText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Submit_RejectsUnknownBackend_AndNeverRoutesOnlineDownloadForceOrCodeOperations()
    {
        McpToolRouter router = CreateConfiguredRouter();

        JsonObject unknownBackend = await CallAsync(router, Submit,
            """{"backend":"siemens-tia","operation":"project_inspect","arguments":{}}""");
        Assert.True(IsError(unknownBackend));
        Assert.Contains("backend", ErrorText(unknownBackend), StringComparison.OrdinalIgnoreCase);

        // Backend id is the only free-form-ish field: it must not accept a path or a command line.
        JsonObject backendPath = await CallAsync(router, Submit,
            """{"backend":"..\\..\\python.exe","operation":"doctor"}""");
        Assert.True(IsError(backendPath));

        foreach (string forbidden in new[] { "download", "online", "force", "run", "stop", "reset", "serve", "exec", "script", "native_probe" })
        {
            JsonObject result = await CallAsync(router, Submit,
                $$"""{"backend":"autoshop-h3u","operation":"{{forbidden}}"}""");
            Assert.True(IsError(result));
            Assert.Contains("not available", ErrorText(result), StringComparison.OrdinalIgnoreCase);
        }

        // Path/script shaped operation names are rejected by the identifier charset, not routed.
        foreach (string malformed in new[] { "../escape", "project_inspect;rm", "C:\\x", "project inspect", "project-inspect" })
        {
            JsonObject result = await CallAsync(router, Submit,
                JsonSerializer.Serialize(new { backend = "autoshop-h3u", operation = malformed }));
            Assert.True(IsError(result));
            Assert.DoesNotContain("C:\\", ErrorText(result));
        }
    }

    [Fact]
    public async Task Submit_RejectsMissingParametersExtraFieldsAndNonObjectArguments()
    {
        McpToolRouter router = CreateConfiguredRouter();

        JsonObject missingBackend = await CallAsync(router, Submit, """{"operation":"doctor"}""");
        Assert.True(IsError(missingBackend));
        Assert.Contains("backend", ErrorText(missingBackend), StringComparison.OrdinalIgnoreCase);

        JsonObject missingOperation = await CallAsync(router, Submit, """{"backend":"autoshop-h3u"}""");
        Assert.True(IsError(missingOperation));
        Assert.Contains("operation", ErrorText(missingOperation), StringComparison.OrdinalIgnoreCase);

        // No smuggling of an install directory / flag through an undocumented top-level field.
        JsonObject extraField = await CallAsync(router, Submit,
            """{"backend":"autoshop-h3u","operation":"doctor","installDir":"C:\\Windows","force":true}""");
        Assert.True(IsError(extraField));
        Assert.Contains("Unknown parameter", ErrorText(extraField), StringComparison.OrdinalIgnoreCase);

        JsonObject wrongType = await CallAsync(router, Submit,
            """{"backend":"autoshop-h3u","operation":"project_inspect","arguments":"project"}""");
        Assert.True(IsError(wrongType));
        Assert.Contains("arguments", ErrorText(wrongType), StringComparison.OrdinalIgnoreCase);

        JsonObject tooLarge = await CallAsync(router, Submit,
            "{\"backend\":\"autoshop-h3u\",\"operation\":\"project_inspect\",\"arguments\":{\"project\":\"" + new string('a', 70000) + "\"}}");
        Assert.True(IsError(tooLarge));
        Assert.Contains("too large", ErrorText(tooLarge), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetAndCancel_RejectUnsafeJobIds_AndUnknownJobs()
    {
        McpToolRouter router = CreateConfiguredRouter();

        foreach (string tool in new[] { GetJob, CancelJob })
        {
            foreach (string unsafeJobId in new[] { "..\\..\\state", "../../state", "C:\\state\\x", "job/../../x", "job\u0000id" })
            {
                JsonObject rejected = await CallAsync(router, tool,
                    JsonSerializer.Serialize(new { jobId = unsafeJobId }));
                Assert.True(IsError(rejected));
                Assert.DoesNotContain("C:\\state", ErrorText(rejected));
            }

            JsonObject unknown = await CallAsync(router, tool, """{"jobId":"0123456789abcdef0123456789abcdef"}""");
            Assert.True(IsError(unknown));
            Assert.DoesNotContain(_root, ErrorText(unknown));
        }
    }

    [Fact]
    public async Task Submit_ReturnsJobIdImmediately_ForDoctor_AndTheJobIsPollable()
    {
        McpToolRouter router = CreateConfiguredRouter();

        // No 'arguments' object: the read-only doctor job is the only job these tests execute.
        JsonObject submit = await CallAsync(router, Submit, """{"backend":"autoshop-h3u","operation":"doctor"}""");
        Assert.False(IsError(submit), ErrorText(submit));

        string jobId = submit["jobId"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(jobId));
        Assert.Equal("plc_inovance_get_job", submit["pollWith"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(submit["state"]!.GetValue<string>()));
        Assert.Equal("autoshop-h3u", submit["backend"]!.GetValue<string>());
        Assert.Equal("doctor", submit["operation"]!.GetValue<string>());

        JsonObject listed = await CallAsync(router, ListJobs, "{}");
        Assert.False(IsError(listed), ErrorText(listed));
        string[] listedIds = listed["jobs"]!.AsArray()
            .Select(j => j?["jobId"]?.GetValue<string>() ?? string.Empty)
            .ToArray();
        Assert.Contains(jobId, listedIds);

        JsonObject fetched = await CallAsync(router, GetJob, $$"""{"jobId":"{{jobId}}"}""");
        Assert.False(IsError(fetched), ErrorText(fetched));
        Assert.Equal(jobId, fetched["jobId"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(fetched["state"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ListAndCancel_RejectUnexpectedParameters()
    {
        McpToolRouter router = CreateConfiguredRouter();

        JsonObject listWithParameters = await CallAsync(router, ListJobs, """{"backend":"autoshop-h3u"}""");
        Assert.True(IsError(listWithParameters));
        Assert.Contains("Unknown parameter", ErrorText(listWithParameters), StringComparison.OrdinalIgnoreCase);

        JsonObject cancelWithForce = await CallAsync(router, CancelJob,
            """{"jobId":"0123456789abcdef0123456789abcdef","force":true}""");
        Assert.True(IsError(cancelWithForce));
        Assert.Contains("Unknown parameter", ErrorText(cancelWithForce), StringComparison.OrdinalIgnoreCase);
    }
}
