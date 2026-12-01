using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using PlcMcp.Engineering.Inovance;

namespace PlcMcp.Engineering.Tests;

/// <summary>
/// Mock-driven unit tests for <see cref="AutoShopReuseBackend"/> after the shared-module
/// integration (ReuseWorkspace / ReuseProcessRunner / ReuseBuildEvidenceVerifier /
/// AutoShopRuntimeDoctor). No AutoShop install, vendor DLL, Python or PLC is touched: the process
/// boundary is a fake <see cref="IReuseProcessRunner"/> and the native gate a fake
/// <see cref="IAutoShopRuntimeInspector"/>. Covers the contract acceptance list: doctor
/// (uncached), unknown operation, argument/path rejection, profile identity gate, native runtime
/// gate, success JSON, strict JSON envelope rejection matrix, non-zero exit, timeout/cancellation/
/// exception with source re-verification, source-change detection on reads, and native build
/// evidence (raw upstream compile_copy schema; workflow summaries rejected).
/// </summary>
public sealed class InovanceAutoShopReuseTests : IDisposable
{
    private readonly string _workspace;

    public InovanceAutoShopReuseTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "autoshop_reuse_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true); }
        catch { /* best effort */ }
    }

    // ------------------------------------------------------------------ fakes

    private sealed class FakeRunner : IReuseProcessRunner
    {
        public ReuseProcessRequest? LastRequest { get; private set; }
        public int CallCount { get; private set; }
        public Func<ReuseProcessRequest, ReuseProcessResult>? Factory { get; set; }
        public Action<ReuseProcessRequest>? SideEffect { get; set; }
        public Func<ReuseProcessRequest, Exception>? Thrower { get; set; }

        public Task<ReuseProcessResult> RunAsync(ReuseProcessRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            CallCount++;
            SideEffect?.Invoke(request);
            cancellationToken.ThrowIfCancellationRequested();
            if (Thrower is not null) throw Thrower(request);
            var result = Factory?.Invoke(request) ?? new ReuseProcessResult(0, OkJson(), "");
            return Task.FromResult(result);
        }
    }

    private sealed class FakeInspector : IAutoShopRuntimeInspector
    {
        private readonly Func<string, string, ReuseResult> _factory;
        public int CallCount { get; private set; }

        public FakeInspector(bool available)
            : this((_, _) => available
                ? new ReuseResult(true, "ok", "available")
                : new ReuseResult(false, "native_runtime_unavailable", "vendor DLL fingerprint mismatch"))
        {
        }

        private FakeInspector(Func<string, string, ReuseResult> factory) => _factory = factory;

        public Task<ReuseResult> InspectAsync(string installDir, string profileJsonPath, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(_factory(installDir, profileJsonPath));
        }
    }

    private static readonly string EmbeddedProfileJson =
        "{\"profile\":\"h3u-4.10.2.4-local-1\",\"mfc_sha256\":\"" + "a1" + new string('0', 62) + "\"," +
        "\"files\":{\"Global.dll\":\"" + new string('b', 64) + "\"}}";

    private ReuseConfiguration BaseConfig()
    {
        // Command fixture: worker and python exist (never executed by the fake runner).
        File.WriteAllText(Path.Combine(_workspace, "autoshop_worker.py"), "# wrapper placeholder");
        File.WriteAllBytes(Path.Combine(_workspace, "python.exe"), new byte[] { 0x4D, 0x5A });

        return new ReuseConfiguration
        {
            WorkspaceRoot = _workspace,
            StateRoot = _workspace,
            PythonExecutablePath = Path.Combine(_workspace, "python.exe"),
            AutoShopWorkerPath = Path.Combine(_workspace, "autoshop_worker.py"),
            AutoShopProfilePath = Path.Combine(_workspace, "profile.json"),
            AutoShopInstallDirectory = Path.Combine(_workspace, "install"),
            TimeoutSeconds = 30,
            MaxOutputBytes = 1024 * 1024,
            EnableOfflineBuild = false,
        };
    }

    /// <summary>Creates a configured profile byte-identical to the upstream profile bundled with the wrapper.</summary>
    private void SetupConsistentProfile()
    {
        var embedded = Path.Combine(_workspace, "upstream", "src", "autoshop_mcp", "native");
        Directory.CreateDirectory(embedded);
        File.WriteAllText(Path.Combine(embedded, "profile.json"), EmbeddedProfileJson);
        File.WriteAllText(Path.Combine(_workspace, "profile.json"), EmbeddedProfileJson);
    }

    private string MakeProject(string name = "proj")
    {
        string dir = Path.Combine(_workspace, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "MAIN.IL"), "LD X0\nSTL Y0\n");
        File.WriteAllText(Path.Combine(dir, "demo.hcp"), "<index/>");
        return dir;
    }

    private static JsonElement Args(object o) => JsonSerializer.SerializeToElement(o);

    private static string OkJson(string dataJson = "{\"files\":[]}", bool native = false) =>
        "{\"success\":true,\"code\":\"ok\",\"message\":\"\",\"data\":" + dataJson +
        ",\"outcomeUnknown\":false,\"nativeCompiled\":" + (native ? "true" : "false") + "}";

    private static string Sha256Of(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    // ------------------------------------------------------------------ doctor

    [Fact]
    public async Task Doctor_IsReadonly_AndNeverCached_ReinspectsEachCall()
    {
        var config = BaseConfig();
        SetupConsistentProfile();
        var runner = new FakeRunner();
        var inspector = new FakeInspector(available: false);
        var backend = new AutoShopReuseBackend(config, runner, inspector);

        Assert.Equal("autoshop-h3u", backend.Id);

        var first = await backend.DoctorAsync();
        Assert.False(first.Success);
        Assert.Equal("native_runtime_unavailable", first.Code);

        await backend.DoctorAsync();
        Assert.Equal(2, inspector.CallCount); // fresh fingerprint read every call, no cache
        Assert.Equal(0, runner.CallCount);    // doctor never spawns a process
    }

    [Fact]
    public async Task Doctor_RejectsDoctoredProfile_DifferentFromEmbeddedUpstream()
    {
        var config = BaseConfig();
        SetupConsistentProfile();
        // Configure a DIFFERENT profile than the upstream embedded one (gate-bypass attempt).
        File.WriteAllText(Path.Combine(_workspace, "profile.json"),
            EmbeddedProfileJson.Replace(new string('b', 64), new string('c', 64)));

        var backend = new AutoShopReuseBackend(config, new FakeRunner(), new FakeInspector(true));
        var result = await backend.DoctorAsync();

        Assert.False(result.Success);
        Assert.Equal("profile_identity_mismatch", result.Code);
    }

    [Fact]
    public async Task NativeOperation_IdentityMismatch_Unsupported_WithoutRunning()
    {
        var config = BaseConfig();
        SetupConsistentProfile();
        File.WriteAllText(Path.Combine(_workspace, "profile.json"), "{\"profile\":\"evil-1.0-local-9\"}");

        var runner = new FakeRunner();
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("native_compile_copy", Args(new { project = "proj", dest = "out1" }));
        Assert.False(result.Success);
        Assert.Equal("unsupported", result.Code);
        Assert.Contains("upstream-pinned profile", result.Message);
        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task NativeOperation_ReinspectsRuntimeGate_EveryCall()
    {
        var config = BaseConfig();
        SetupConsistentProfile();
        config.EnableOfflineBuild = true;
        var runner = new FakeRunner();
        var inspector = new FakeInspector(available: false);
        var backend = new AutoShopReuseBackend(config, runner, inspector);
        MakeProject();

        await backend.ExecuteAsync("symbols_read", Args(new { project = "proj" }));
        await backend.ExecuteAsync("symbols_read", Args(new { project = "proj" }));

        Assert.Equal(2, inspector.CallCount); // gate re-read; a swapped DLL takes effect immediately
        Assert.Equal(0, runner.CallCount);
    }

    // ------------------------------------------------------------------ offline usability

    [Fact]
    public async Task OfflineInspect_Works_WithoutCompatibleDll_OrProfileFixture()
    {
        var config = BaseConfig(); // no profile files at all; install dir does not exist
        var runner = new FakeRunner { Factory = _ => new ReuseProcessResult(0, OkJson(), "") };
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(available: false));

        MakeProject();
        var result = await backend.ExecuteAsync("project_inspect", Args(new { project = "proj" }));

        Assert.True(result.Success); // pure offline reads are not gated by DLL compatibility
        Assert.Equal(1, runner.CallCount);
    }

    [Fact]
    public async Task MissingWorkerFile_IsRejected_BeforeRunning()
    {
        var config = BaseConfig();
        config.AutoShopWorkerPath = Path.Combine(_workspace, "does_not_exist.py");
        var runner = new FakeRunner();
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));

        var result = await backend.ExecuteAsync("capabilities", Args(new { }));
        Assert.False(result.Success);
        Assert.Equal("worker_not_found", result.Code);
        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task EmptyWorkerPath_IsRejected_NoGetFullPathOfEmpty()
    {
        var config = BaseConfig();
        config.AutoShopWorkerPath = string.Empty;
        var backend = new AutoShopReuseBackend(config, new FakeRunner(), new FakeInspector(true));

        var result = await backend.ExecuteAsync("capabilities", Args(new { }));
        Assert.False(result.Success);
        Assert.Equal("worker_not_configured", result.Code);
    }

    // ------------------------------------------------------------------ unknown operation

    [Fact]
    public async Task Execute_Rejects_UnknownOperation_WithoutRunning()
    {
        var runner = new FakeRunner();
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));

        foreach (var op in new[] { "serve", "native_compile_probe", "run_plc", "" })
        {
            var result = await backend.ExecuteAsync(op, Args(new { }));
            Assert.False(result.Success);
            Assert.Equal("operation_rejected", result.Code);
        }
        Assert.Equal(0, runner.CallCount);
    }

    // ------------------------------------------------------------------ argument validation

    [Fact]
    public async Task Execute_Rejects_MissingRequired_And_Null_Parameter()
    {
        var runner = new FakeRunner();
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));
        MakeProject();

        // missing dest
        var r1 = await backend.ExecuteAsync("il_patch_copy",
            Args(new { project = "proj", file = "MAIN.IL", expected_sha256 = new string('a', 64), old_text = "x", new_text = "y" }));
        Assert.False(r1.Success);
        Assert.Equal("invalid_arguments", r1.Code);

        // required parameter explicitly null
        using var nullDoc = JsonDocument.Parse("{\"project\":\"proj\",\"file\":null}");
        var r2 = await backend.ExecuteAsync("il_read", nullDoc.RootElement.Clone());
        Assert.False(r2.Success);
        Assert.Equal("invalid_arguments", r2.Code);

        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task Execute_Rejects_UnknownParameter_And_WrongTypes()
    {
        var runner = new FakeRunner();
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));
        MakeProject();

        var r1 = await backend.ExecuteAsync("project_search",
            Args(new { project = "proj", query = "X0", regex = true }));
        Assert.False(r1.Success);
        Assert.Equal("invalid_arguments", r1.Code);
        Assert.Contains("regex", r1.Message);

        // limit must be an integer, not a string
        using var badDoc = JsonDocument.Parse("{\"project\":\"proj\",\"query\":\"X0\",\"limit\":\"20\"}");
        var r2 = await backend.ExecuteAsync("project_search", badDoc.RootElement.Clone());
        Assert.False(r2.Success);
        Assert.Equal("invalid_arguments", r2.Code);

        Assert.Equal(0, runner.CallCount);
    }

    // ------------------------------------------------------------------ path rejection

    [Fact]
    public async Task Execute_Rejects_PathEscape_BeforeRunning()
    {
        var runner = new FakeRunner();
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));

        var result = await backend.ExecuteAsync("project_inspect", Args(new { project = "../../Windows" }));
        Assert.False(result.Success);
        Assert.Equal("path_rejected", result.Code);
        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task Execute_Rejects_MissingSource_ExistingDestination_And_BadBasename()
    {
        var runner = new FakeRunner();
        var config = BaseConfig();
        config.EnableOfflineBuild = true;
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));

        // source does not exist
        var r0 = await backend.ExecuteAsync("project_inspect", Args(new { project = "ghost" }));
        Assert.False(r0.Success);
        Assert.Equal("path_rejected", r0.Code);

        MakeProject();
        // dest already exists
        Directory.CreateDirectory(Path.Combine(_workspace, "taken"));
        var r1 = await backend.ExecuteAsync("il_patch_copy",
            Args(new { project = "proj", file = "MAIN.IL", expected_sha256 = new string('a', 64), old_text = "x", new_text = "y", dest = "taken" }));
        Assert.False(r1.Success);
        Assert.Equal("path_rejected", r1.Code);

        // file basename with a separator
        var r2 = await backend.ExecuteAsync("il_patch_copy",
            Args(new { project = "proj", file = "../escape.IL", expected_sha256 = new string('a', 64), old_text = "x", new_text = "y", dest = "fresh" }));
        Assert.False(r2.Success);
        Assert.Equal("path_rejected", r2.Code);

        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task Execute_Rejects_Destination_Inside_Source()
    {
        var runner = new FakeRunner();
        var config = BaseConfig();
        config.EnableOfflineBuild = true;
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));

        MakeProject();
        var result = await backend.ExecuteAsync("project_export", Args(new { project = "proj", dest = "proj/sub" }));
        Assert.False(result.Success);
        Assert.Equal("path_rejected", result.Code);
        Assert.Equal(0, runner.CallCount);
    }

    // ------------------------------------------------------------------ native / offline gates

    [Fact]
    public async Task Execute_NativeGate_FailsClosed_Unsupported_WithoutRunning()
    {
        var config = BaseConfig();
        SetupConsistentProfile();
        config.EnableOfflineBuild = true;
        var runner = new FakeRunner();
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(available: false));

        MakeProject();
        var result = await backend.ExecuteAsync("native_compile_copy", Args(new { project = "proj", dest = "out1" }));

        Assert.False(result.Success);
        Assert.Equal("unsupported", result.Code);
        Assert.Equal(0, runner.CallCount); // vendor DLL never invoked when the gate is closed
    }

    [Fact]
    public async Task Execute_MutatingWithoutOfflineBuild_IsRejected_WithoutRunning()
    {
        var runner = new FakeRunner();
        var config = BaseConfig(); // EnableOfflineBuild = false
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));

        MakeProject();
        var result = await backend.ExecuteAsync("il_patch_copy",
            Args(new { project = "proj", file = "MAIN.IL", expected_sha256 = new string('a', 64), old_text = "x", new_text = "y", dest = "out1" }));
        Assert.False(result.Success);
        Assert.Equal("offline_build_disabled", result.Code);
        Assert.Equal(0, runner.CallCount);
    }

    // ------------------------------------------------------------------ success wiring

    [Fact]
    public async Task Execute_ReadOperation_ReturnsData_AndWiresProcessCorrectly()
    {
        var runner = new FakeRunner { Factory = _ => new ReuseProcessResult(0, OkJson(), "") };
        var config = BaseConfig();
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));

        MakeProject();
        var result = await backend.ExecuteAsync("project_inspect", Args(new { project = "proj" }));

        Assert.True(result.Success);
        Assert.Equal("ok", result.Code);
        Assert.NotNull(result.Data);
        Assert.False(result.NativeCompiled);

        Assert.NotNull(runner.LastRequest);
        Assert.Equal(Path.GetFullPath(Path.Combine(_workspace, "python.exe")), runner.LastRequest!.ExecutablePath);
        Assert.Equal(new[]
        {
            "-I", "-B", Path.GetFullPath(Path.Combine(_workspace, "autoshop_worker.py")),
        }, runner.LastRequest!.Arguments);

        using var req = JsonDocument.Parse(runner.LastRequest!.StandardInput!);
        Assert.Equal("project_inspect", req.RootElement.GetProperty("operation").GetString());
        Assert.Equal(Path.GetFullPath(Path.Combine(_workspace, "install")), req.RootElement.GetProperty("installDir").GetString());
        Assert.StartsWith(_workspace, req.RootElement.GetProperty("arguments").GetProperty("project").GetString());
    }

    [Fact]
    public async Task Execute_Strips_CallerInstallDir_AndUsesConfigured()
    {
        var config = BaseConfig();
        SetupConsistentProfile();
        var runner = new FakeRunner { Factory = _ => new ReuseProcessResult(0, OkJson(), "") };
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));
        MakeProject();

        await backend.ExecuteAsync("symbols_read", Args(new { project = "proj", install_dir = @"D:\evil" }));

        using var req = JsonDocument.Parse(runner.LastRequest!.StandardInput!);
        Assert.False(req.RootElement.GetProperty("arguments").TryGetProperty("install_dir", out _));
    }

    // ------------------------------------------------------------------ strict envelope matrix

    [Theory]
    [InlineData("trailing comma", "{\"success\":true,\"code\":\"ok\",\"message\":\"\",\"data\":{},\"outcomeUnknown\":false,\"nativeCompiled\":false,}")]
    [InlineData("comment", "// envelope\n{\"success\":true,\"code\":\"ok\",\"message\":\"\",\"data\":{},\"outcomeUnknown\":false,\"nativeCompiled\":false}")]
    [InlineData("duplicate field", "{\"success\":true,\"success\":false,\"code\":\"ok\",\"message\":\"\",\"data\":{},\"outcomeUnknown\":false,\"nativeCompiled\":false}")]
    [InlineData("missing field", "{\"success\":true,\"code\":\"ok\",\"message\":\"\",\"data\":{},\"outcomeUnknown\":false}")]
    [InlineData("unknown field", "{\"success\":true,\"code\":\"ok\",\"message\":\"\",\"data\":{},\"outcomeUnknown\":false,\"nativeCompiled\":false,\"extra\":1}")]
    [InlineData("wrong type", "{\"success\":\"true\",\"code\":\"ok\",\"message\":\"\",\"data\":{},\"outcomeUnknown\":false,\"nativeCompiled\":false}")]
    [InlineData("two documents", "{\"success\":true,\"code\":\"ok\",\"message\":\"\",\"data\":{},\"outcomeUnknown\":false,\"nativeCompiled\":false}{}")]
    [InlineData("empty", "")]
    [InlineData("not json", "this is not json")]
    public async Task Execute_Rejects_StrictEnvelopeViolations(string label, string stdout)
    {
        _ = label;
        var runner = new FakeRunner { Factory = _ => new ReuseProcessResult(0, stdout, "") };
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));

        var result = await backend.ExecuteAsync("capabilities", Args(new { }));
        Assert.False(result.Success);
        Assert.Equal("invalid_response", result.Code);
    }

    [Fact]
    public async Task Execute_Rejects_SuccessWithOutcomeUnknown()
    {
        var stdout = "{\"success\":true,\"code\":\"ok\",\"message\":\"\",\"data\":{},\"outcomeUnknown\":true,\"nativeCompiled\":false}";
        var runner = new FakeRunner { Factory = _ => new ReuseProcessResult(0, stdout, "") };
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));

        var result = await backend.ExecuteAsync("capabilities", Args(new { }));
        Assert.False(result.Success);
        Assert.Equal("invalid_envelope", result.Code);
        Assert.True(result.OutcomeUnknown);
    }

    [Fact]
    public async Task Execute_Rejects_NonCompileOperation_FakingNativeCompiled()
    {
        var runner = new FakeRunner { Factory = _ => new ReuseProcessResult(0, OkJson("{\"files\":[]}", native: true), "") };
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("project_inspect", Args(new { project = "proj" }));
        Assert.False(result.Success);
        Assert.Equal("invalid_envelope", result.Code);
        Assert.False(result.NativeCompiled);
    }

    [Fact]
    public async Task Execute_Rejects_NativeClaim_UnsupportedByData()
    {
        // envelope says nativeCompiled=true but data lacks native_compiled=true
        var runner = new FakeRunner { Factory = _ => new ReuseProcessResult(0, OkJson("{\"files\":[]}", native: true), "") };
        var config = BaseConfig();
        SetupConsistentProfile();
        config.EnableOfflineBuild = true;
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("native_compile_copy", Args(new { project = "proj", dest = "out1" }));
        Assert.False(result.Success);
        Assert.Equal("invalid_envelope", result.Code);
    }

    [Fact]
    public async Task Execute_SuccessJson_ButNonZeroExit_FailsClosed()
    {
        var runner = new FakeRunner { Factory = _ => new ReuseProcessResult(3, OkJson(), "") };
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("project_audit", Args(new { project = "proj" }));
        Assert.False(result.Success);
        Assert.Equal("exit_status_mismatch", result.Code);
    }

    // ------------------------------------------------------------------ terminal paths + source re-verification

    [Fact]
    public async Task Execute_UpstreamFailure_PassesThroughCode()
    {
        var stdout = "{\"success\":false,\"code\":\"old_text_not_found\",\"message\":\"nope\",\"data\":{\"x\":1},\"outcomeUnknown\":false,\"nativeCompiled\":false}";
        var runner = new FakeRunner { Factory = _ => new ReuseProcessResult(1, stdout, "traceback") };
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("il_read", Args(new { project = "proj", file = "MAIN.IL" }));
        Assert.False(result.Success);
        Assert.Equal("old_text_not_found", result.Code);
        Assert.False(result.OutcomeUnknown); // source untouched
    }

    [Fact]
    public async Task Execute_Timeout_MapsOutcomeUnknown_NoRetry()
    {
        var runner = new FakeRunner { Factory = _ => new ReuseProcessResult(null, "", "", TimedOut: true) };
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));

        var result = await backend.ExecuteAsync("capabilities", Args(new { }));
        Assert.False(result.Success);
        Assert.True(result.OutcomeUnknown);
        Assert.Equal("outcome_unknown", result.Code);
        Assert.Equal(1, runner.CallCount); // never retried
    }

    [Fact]
    public async Task Execute_TimeoutWithChangedSource_SurfacesSourceChange()
    {
        var runner = new FakeRunner
        {
            SideEffect = _ => File.WriteAllText(Path.Combine(_workspace, "proj", "INJECTED.txt"), "x"),
            Factory = _ => new ReuseProcessResult(null, "", "", TimedOut: true),
        };
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("project_inspect", Args(new { project = "proj" }));
        Assert.Equal("outcome_unknown", result.Code);
        Assert.True(result.OutcomeUnknown);
        Assert.Contains("changed during the run", result.Message);
    }

    [Fact]
    public async Task Execute_FailureJsonWithChangedSource_SetsOutcomeUnknownAndWarns()
    {
        var stdout = "{\"success\":false,\"code\":\"native_compile_failed\",\"message\":\"boom\",\"data\":null,\"outcomeUnknown\":false,\"nativeCompiled\":false}";
        var runner = new FakeRunner
        {
            SideEffect = _ => File.WriteAllText(Path.Combine(_workspace, "proj", "INJECTED.txt"), "x"),
            Factory = _ => new ReuseProcessResult(1, stdout, ""),
        };
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("il_read", Args(new { project = "proj", file = "MAIN.IL" }));
        Assert.False(result.Success);
        Assert.True(result.OutcomeUnknown);   // failed AND source changed => unknown, not ignorable
        Assert.Contains("changed during the run", result.Message);
    }

    [Fact]
    public async Task Execute_BadJsonWithChangedSource_SurfacesSourceChange()
    {
        var runner = new FakeRunner
        {
            SideEffect = _ => File.WriteAllText(Path.Combine(_workspace, "proj", "INJECTED.txt"), "x"),
            Factory = _ => new ReuseProcessResult(0, "not json", ""),
        };
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("project_inspect", Args(new { project = "proj" }));
        Assert.False(result.Success);
        Assert.Equal("source_changed", result.Code);
        Assert.True(result.OutcomeUnknown);
    }

    [Fact]
    public async Task Execute_Cancellation_Propagates_ButReportsSourceChange()
    {
        var runner = new FakeRunner
        {
            SideEffect = _ => File.WriteAllText(Path.Combine(_workspace, "proj", "INJECTED.txt"), "x"),
            Thrower = _ => new OperationCanceledException("killed"),
        };
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));
        MakeProject();

        var ex = await Assert.ThrowsAsync<OperationCanceledException>(
            () => backend.ExecuteAsync("project_inspect", Args(new { project = "proj" })));
        Assert.Contains("changed during the cancelled run", ex.Message);
        Assert.Equal(1, runner.CallCount); // cancellation is never retried
    }

    [Fact]
    public async Task Execute_RunnerException_WithChangedSource_WrapsIntoIOException()
    {
        var runner = new FakeRunner
        {
            SideEffect = _ => File.WriteAllText(Path.Combine(_workspace, "proj", "INJECTED.txt"), "x"),
            Thrower = _ => new InvalidOperationException("process start failed"),
        };
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));
        MakeProject();

        var ex = await Assert.ThrowsAnyAsync<IOException>(
            () => backend.ExecuteAsync("project_inspect", Args(new { project = "proj" })));
        Assert.Contains("changed during the failed run", ex.Message);
    }

    [Fact]
    public async Task Execute_ReadSuccessWithChangedSource_IsRejected()
    {
        var runner = new FakeRunner
        {
            // even a read operation must prove its sources unchanged (shared ReuseWorkspace verify)
            SideEffect = _ => File.WriteAllText(Path.Combine(_workspace, "proj", "MAIN.IL"), "TAMPERED\n"),
            Factory = _ => new ReuseProcessResult(0, OkJson(), ""),
        };
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("project_inspect", Args(new { project = "proj" }));
        Assert.False(result.Success);
        Assert.Equal("source_changed", result.Code);
    }

    [Fact]
    public async Task Execute_DiffOperation_Snapshots_Both_Directories()
    {
        var runner = new FakeRunner
        {
            // the wrapper writes into the AFTER directory only
            SideEffect = _ => File.WriteAllText(Path.Combine(_workspace, "after", "NEW.IL"), "LD X1\n"),
            Factory = _ => new ReuseProcessResult(0, OkJson(), ""),
        };
        var backend = new AutoShopReuseBackend(BaseConfig(), runner, new FakeInspector(true));
        MakeProject("before");
        MakeProject("after");

        var result = await backend.ExecuteAsync("project_diff", Args(new { before = "before", after = "after" }));
        Assert.False(result.Success);
        Assert.Equal("source_changed", result.Code);
    }

    // ------------------------------------------------------------------ native build evidence (shared verifier, real upstream schema)

    private sealed record CompileReport(string Destination, string OutputSha, string ProjectDir, string ArchivePath, string ArchiveSha)
    {
        public string ToJson() =>
            "{\"ok\":true,\"native_compiled\":true,\"source_unchanged\":true,\"configuration_unchanged\":true,\"destination\":\"" + JsonEscape(Destination) + "\"," +
            "\"blocks\":[\"MAIN.IL\"],\"fresh_block_coverage\":1," +
            "\"passes\":[{\"pass\":1,\"returncode\":0,\"missing_blocks\":[],\"output_sha256\":\"" + OutputSha + "\"}," +
            "{\"pass\":2,\"returncode\":0,\"missing_blocks\":[],\"output_sha256\":\"" + OutputSha + "\"}]," +
            "\"diagnostics\":[],\"output_sha256\":\"" + OutputSha + "\"," +
            "\"generated\":{\"Output.prg\":\"" + OutputSha + "\"}," +
            "\"project\":\"" + JsonEscape(ProjectDir) + "\",\"archive\":\"" + JsonEscape(ArchivePath) + "\"," +
            "\"archive_sha256\":\"" + ArchiveSha + "\"}";
    }

    private static string JsonEscape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>Writes a fresh dest with the exact artifacts an upstream compile_copy would publish.</summary>
    private string CreateCompiledArtifacts(string destName, out string reportJson)
    {
        string dest = Path.Combine(_workspace, destName);
        string projectDir = Path.Combine(dest, "project");
        Directory.CreateDirectory(projectDir);
        string logDirectory = Path.Combine(dest, "logs");
        Directory.CreateDirectory(logDirectory);
        File.WriteAllText(Path.Combine(logDirectory, "pass-01.log"), "compile_finished w=2 l=0\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(logDirectory, "pass-02.log"), "compile_finished w=2 l=0\n", new UTF8Encoding(false));
        byte[] prg = Encoding.UTF8.GetBytes("NATIVE-MACHINE-CODE");
        File.WriteAllBytes(Path.Combine(projectDir, "Output.prg"), prg);
        byte[] zip = Encoding.UTF8.GetBytes("PK-FAKE-COMPILED-PROJECT");
        string archivePath = Path.Combine(dest, "compiled-project.zip");
        File.WriteAllBytes(archivePath, zip);
        reportJson = new CompileReport(dest, Sha256Of(prg), projectDir, archivePath, Sha256Of(zip)).ToJson();
        return dest;
    }

    [Fact]
    public async Task Execute_NativeCompile_WithoutArtifact_IsNotSuccessful()
    {
        // wrapper claims native success, produces NO compiled-project.zip on disk
        var runner = new FakeRunner
        {
            Factory = _ => new ReuseProcessResult(0, OkJson(ReportJsonWithoutArtifact(), native: true), ""),
        };
        var config = BaseConfig();
        SetupConsistentProfile();
        config.EnableOfflineBuild = true;
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("native_compile_copy", Args(new { project = "proj", dest = "out1" }));
        Assert.False(result.Success);
        Assert.False(result.NativeCompiled);
        Assert.Equal("build_evidence_failed", result.Code);
    }

    private static string ReportJsonWithoutArtifact() =>
        "{\"ok\":true,\"native_compiled\":true,\"source_unchanged\":true,\"configuration_unchanged\":true," +
        "\"output_sha256\":\"" + new string('a', 64) + "\"}"; // summary only: no passes/project/artifact

    [Fact]
    public async Task Execute_NativeCompile_WithValidRawEvidence_IsSuccessful_AndNative()
    {
        var config = BaseConfig();
        SetupConsistentProfile();
        config.EnableOfflineBuild = true;
        var runner = new FakeRunner
        {
            SideEffect = _ =>
            {
                CreateCompiledArtifacts("out1", out var reportJson);
                _lastReport = reportJson;
            },
            Factory = _ => new ReuseProcessResult(0, OkJson(_lastReport!, native: true), ""),
        };
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("native_compile_copy", Args(new { project = "proj", dest = "out1" }));

        Assert.True(result.Success);
        Assert.True(result.NativeCompiled);
    }

    private string? _lastReport;

    [Fact]
    public async Task Execute_ConversionWithoutRawCompileReport_StructuralClaimFailsEvidence()
    {
        // ld_to_il_copy claims nativeCompiled/binary_equivalent but the raw report file is absent
        var data = "{\"ok\":true,\"tool\":\"ld_to_il_copy\",\"native_compiled\":true,\"binary_equivalent\":true," +
                   "\"source_unchanged\":true,\"configuration_unchanged\":true,\"output_sha256\":\"" + new string('d', 64) + "\"}";
        var runner = new FakeRunner
        {
            SideEffect = _ => Directory.CreateDirectory(Path.Combine(_workspace, "out1")),
            Factory = _ => new ReuseProcessResult(0, OkJson(data, native: true), ""),
        };
        var config = BaseConfig();
        SetupConsistentProfile();
        config.EnableOfflineBuild = true;
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("ld_to_il_copy", Args(new { project = "proj", file = "MAIN.LD", dest = "out1" }));
        Assert.False(result.Success);
        Assert.False(result.NativeCompiled);
        Assert.Equal("build_evidence_failed", result.Code);
    }

    [Fact]
    public async Task Execute_ConversionWithRawCompiledReport_VerifiesEvidence()
    {
        var config = BaseConfig();
        SetupConsistentProfile();
        config.EnableOfflineBuild = true;
        var runner = new FakeRunner
        {
            SideEffect = _ =>
            {
                // conversion layout: dest/compiled/compile-report.json is the raw compile report
                string dest = Path.Combine(_workspace, "out1");
                string compiled = Path.Combine(dest, "compiled");
                string projectDir = Path.Combine(compiled, "project");
                Directory.CreateDirectory(projectDir);
                string logDirectory = Path.Combine(compiled, "logs");
                Directory.CreateDirectory(logDirectory);
                File.WriteAllText(Path.Combine(logDirectory, "pass-01.log"), "compile_finished w=2 l=0\n", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(logDirectory, "pass-02.log"), "compile_finished w=2 l=0\n", new UTF8Encoding(false));
                byte[] prg = Encoding.UTF8.GetBytes("NATIVE-MACHINE-CODE");
                File.WriteAllBytes(Path.Combine(projectDir, "Output.prg"), prg);
                byte[] zip = Encoding.UTF8.GetBytes("PK-FAKE-COMPILED-PROJECT");
                string archive = Path.Combine(compiled, "compiled-project.zip");
                File.WriteAllBytes(archive, zip);
                var raw = new CompileReport(compiled, Sha256Of(prg), projectDir, archive, Sha256Of(zip));
                File.WriteAllText(Path.Combine(compiled, "compile-report.json"), raw.ToJson());
                _lastReport = raw.ToJson();
            },
            Factory = _ =>
            {
                var raw = JsonDocument.Parse(_lastReport!);
                var summary = "{\"ok\":true,\"tool\":\"ld_to_il_copy\",\"native_compiled\":true,\"binary_equivalent\":true," +
                              "\"source_unchanged\":true,\"configuration_unchanged\":true," +
                              "\"output_sha256\":" + raw.RootElement.GetProperty("output_sha256").GetRawText() + "}";
                return new ReuseProcessResult(0, OkJson(summary, native: true), "");
            },
        };
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("ld_to_il_copy", Args(new { project = "proj", file = "MAIN.LD", dest = "out1" }));
        Assert.True(result.Success);
        Assert.True(result.NativeCompiled);
    }

    [Fact]
    public async Task Execute_WorkflowBuildCopy_SummaryOnly_RejectedAsBuildEvidenceFailed()
    {
        // workflows._pipeline publishes only a stage summary; the raw compile report is gone.
        var summary = "{\"ok\":true,\"tool\":\"project_build_copy\",\"native_compiled\":true," +
                      "\"source_unchanged\":true,\"configuration_unchanged\":true," +
                      "\"output_sha256\":\"" + new string('e', 64) + "\"," +
                      "\"stages\":[{\"stage\":\"compile\",\"ok\":true}]}";
        var runner = new FakeRunner
        {
            SideEffect = _ => Directory.CreateDirectory(Path.Combine(_workspace, "out1")),
            Factory = _ => new ReuseProcessResult(0, OkJson(summary, native: true), ""),
        };
        var config = BaseConfig();
        SetupConsistentProfile();
        config.EnableOfflineBuild = true;
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("project_build_copy", Args(new { project = "proj", dest = "out1" }));
        Assert.False(result.Success);
        Assert.False(result.NativeCompiled);
        Assert.Equal("build_evidence_failed", result.Code);
    }

    [Fact]
    public async Task Execute_SymbolsReadNative_NonCompile_SucceedsStructurally_NotNativeCompiled()
    {
        var data = "{\"ok\":true,\"tool\":\"symbols_read\",\"file\":\"VarList.gdt\",\"sha256\":\"" + new string('f', 64) +
                   "\",\"rows\":[],\"source_unchanged\":true}";
        var runner = new FakeRunner { Factory = _ => new ReuseProcessResult(0, OkJson(data), "") };
        var config = BaseConfig();
        SetupConsistentProfile();
        var backend = new AutoShopReuseBackend(config, runner, new FakeInspector(true));
        MakeProject();

        var result = await backend.ExecuteAsync("symbols_read", Args(new { project = "proj" }));
        Assert.True(result.Success);
        Assert.False(result.NativeCompiled); // reads are never reported as native compiles
    }
}
