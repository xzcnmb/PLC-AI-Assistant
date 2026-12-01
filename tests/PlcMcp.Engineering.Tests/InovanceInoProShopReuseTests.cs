using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlcMcp.Engineering.Inovance;

namespace PlcMcp.Engineering.Tests;

/// <summary>
/// Mock-runner tests for the InoProShop offline adapter. No real InoProShop installation, IDE, driver or
/// PLC is involved: the fake <see cref="IReuseProcessRunner"/> emulates the driver's environment-file
/// handshake so the C# gates, working-copy policy, hash lock and result verification can be exercised
/// deterministically.
/// </summary>
public class InovanceInoProShopReuseTests : IDisposable
{
    private const string Profile = "InoProShop V1.9.1.6";
    private const string ExpectedVersion = "1.9.1.6";

    private readonly string _root;
    private readonly string _workspace;
    private readonly string _sourceDirectory;
    private readonly string _sourceProject;
    private readonly string _stateRoot;
    private readonly string _exePath;
    private readonly string _driverPath;
    private readonly string _driverSha256;
    private readonly RecordingRunner _runner = new();

    public InovanceInoProShopReuseTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "PlcMcp_InoProShopTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);

        _workspace = Path.Combine(_root, "workspace");
        _sourceDirectory = Path.Combine(_workspace, "projects", "demo");
        Directory.CreateDirectory(_sourceDirectory);

        _sourceProject = Path.Combine(_sourceDirectory, "Demo.project");
        File.WriteAllText(_sourceProject, "INOPROSHOP-PROJECT-BINARY\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(_sourceDirectory, "Demo.notes.txt"), "notes\n", new UTF8Encoding(false));

        // State root nested inside the source directory: it must never be copied into a working copy.
        _stateRoot = Path.Combine(_sourceDirectory, "state");
        Directory.CreateDirectory(_stateRoot);
        File.WriteAllText(Path.Combine(_stateRoot, "jobs.json"), "{}\n", new UTF8Encoding(false));

        _exePath = Path.Combine(_root, "InoProShop.exe");
        File.WriteAllBytes(_exePath, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });

        _driverPath = Path.Combine(_root, "offline_driver.py");
        File.WriteAllText(_driverPath, "# mock InoProShop offline driver\n", new UTF8Encoding(false));
        _driverSha256 = Sha256File(_driverPath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    // ------------------------------------------------------------------ fixtures

    private ReuseConfiguration CreateConfig() => new()
    {
        WorkspaceRoot = _workspace,
        StateRoot = _stateRoot,
        InoProShopExecutablePath = _exePath,
        InoProShopProfile = Profile,
        InoProShopVersion = ExpectedVersion,
        InoProShopDriverPath = _driverPath,
        InoProShopDriverSha256 = _driverSha256,
        EnableOfflineBuild = true,
        TimeoutSeconds = 5,
        MaxOutputBytes = 1024 * 1024,
    };

    private InoProShopReuseBackend CreateBackend(ReuseConfiguration? config = null, string? reportedVersion = ExpectedVersion)
        => new(config ?? CreateConfig(), _runner, new LocalInoProShopInstallationInspector(_ => reportedVersion));

    private string NewDest(string name) => Path.Combine(_workspace, "work", name);

    private JsonElement Args(object payload) => JsonSerializer.SerializeToElement(payload);

    private JsonElement InspectArgs(string? dest = null)
        => Args(new { project = _sourceProject, dest = dest ?? NewDest("copy") });

    /// <summary>Fake driver: contract-compliant success payload (operation, working projectPath, version).</summary>
    private void UseSuccessfulDriver(int exitCode = 0, bool nativeCompiled = false)
        => UseSuccessfulDriverWithData(
            (_, projectPath) => new
            {
                operation = "inspect",
                projectPath,
                version = ExpectedVersion,
                driverSha256 = _driverSha256,
            },
            exitCode,
            nativeCompiled);

    /// <summary>Fake driver: success whose <c>data</c> element is fully controlled by the test.</summary>
    private void UseSuccessfulDriverWithData(
        Func<ReuseProcessRequest, string, object> dataFactory,
        int exitCode = 0,
        bool nativeCompiled = false)
    {
        _runner.Handler = (request, _) =>
        {
            var (_, projectPath, _) = ReadRequest(request);
            WriteResult(request, new
            {
                success = true,
                code = "ok",
                message = "driver ok",
                outcomeUnknown = false,
                nativeCompiled,
                data = dataFactory(request, projectPath),
            });
            return Task.FromResult(new ReuseProcessResult(exitCode, string.Empty, string.Empty));
        };
    }

    private sealed class RecordingRunner : IReuseProcessRunner
    {
        public List<ReuseProcessRequest> Requests { get; } = new();

        public Func<ReuseProcessRequest, CancellationToken, Task<ReuseProcessResult>>? Handler { get; set; }

        public Task<ReuseProcessResult> RunAsync(ReuseProcessRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Handler is null
                ? Task.FromResult(new ReuseProcessResult(0, string.Empty, string.Empty))
                : Handler(request, cancellationToken);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static string RequestPath(ReuseProcessRequest request)
        => request.Environment![InoProShopReuseBackend.RequestPathVariable];

    private static string ResultPath(ReuseProcessRequest request)
        => request.Environment![InoProShopReuseBackend.ResultPathVariable];

    private static (string Operation, string ProjectPath, JsonElement Arguments) ReadRequest(ReuseProcessRequest request)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(RequestPath(request)));
        var root = document.RootElement;
        return (
            root.GetProperty("operation").GetString()!,
            root.GetProperty("projectPath").GetString()!,
            root.GetProperty("arguments").Clone());
    }

    private static void WriteResult(ReuseProcessRequest request, object payload)
        => File.WriteAllText(ResultPath(request), JsonSerializer.Serialize(payload), new UTF8Encoding(false));

    private static void WriteRawResult(ReuseProcessRequest request, byte[] bytes)
        => File.WriteAllBytes(ResultPath(request), bytes);

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string? CheckDetail(ReuseResult result, string checkName)
    {
        foreach (var check in result.Data!.Value.GetProperty("checks").EnumerateArray())
        {
            if (string.Equals(check.GetProperty("name").GetString(), checkName, StringComparison.Ordinal))
                return check.GetProperty("detail").GetString();
        }
        return null;
    }

    // ------------------------------------------------------------------ doctor (no IDE)

    [Fact]
    public async Task Doctor_VerifiesVersionAndDriverHash_WithoutLaunchingTheIde()
    {
        var result = await CreateBackend().DoctorAsync();

        Assert.True(result.Success, result.Message);
        Assert.Equal("ok", result.Code);
        Assert.Empty(_runner.Requests);

        var data = result.Data!.Value;
        Assert.Equal("Experimental", data.GetProperty("capability").GetString());
        Assert.Equal(ExpectedVersion, data.GetProperty("actualVersion").GetString());
        Assert.Equal(_driverSha256, data.GetProperty("actualDriverSha256").GetString());
        Assert.False(data.GetProperty("ideLaunched").GetBoolean());

        Assert.StartsWith("Driver SHA-256 verified", CheckDetail(result, "driver_sha256_match")!);
        Assert.StartsWith("Exact executable version", CheckDetail(result, "version_match")!);
    }

    [Fact]
    public async Task Doctor_MissingExecutable_IsUnsupportedAndStartsNothing()
    {
        File.Delete(_exePath);

        var result = await CreateBackend().DoctorAsync();

        Assert.False(result.Success);
        Assert.Equal("inoproshop_executable_missing", result.Code);
        Assert.Equal("Unsupported", result.Data!.Value.GetProperty("capability").GetString());
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Doctor_VersionMismatch_IsUnsupported()
    {
        var result = await CreateBackend(CreateConfig(), reportedVersion: "1.9.0.0").DoctorAsync();

        Assert.False(result.Success);
        Assert.Equal("inoproshop_version_mismatch", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Doctor_DriverHashMismatch_IsUnsupportedAndNeverBypassed()
    {
        var config = CreateConfig();
        config.InoProShopDriverSha256 = new string('a', 64);

        var result = await CreateBackend(config).DoctorAsync();

        Assert.False(result.Success);
        Assert.Equal("inoproshop_driver_sha256_mismatch", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_DoctorOperation_StaysReadOnly()
    {
        var result = await CreateBackend().ExecuteAsync("doctor", Args(new { }));

        Assert.True(result.Success, result.Message);
        Assert.Empty(_runner.Requests);
    }

    // ------------------------------------------------------------------ gates

    [Fact]
    public async Task Execute_RejectsOperationOutsideTheWhitelist()
    {
        var result = await CreateBackend().ExecuteAsync("project_build", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("operation_rejected", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_RequiresOfflineBuildOptIn()
    {
        var config = CreateConfig();
        config.EnableOfflineBuild = false;

        var result = await CreateBackend(config).ExecuteAsync("inspect", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("offline_build_disabled", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_UnsupportedDoctor_BlocksEveryIdeOperation()
    {
        File.Delete(_exePath);

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("inoproshop_executable_missing", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_RejectsProjectOutsideTheWorkspace()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        var outsideProject = Path.Combine(outside, "Evil.project");
        File.WriteAllText(outsideProject, "x", new UTF8Encoding(false));

        var result = await CreateBackend().ExecuteAsync(
            "inspect", Args(new { project = outsideProject, dest = NewDest("copy") }));

        Assert.False(result.Success);
        Assert.Equal("path_rejected", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_RejectsProjectThatIsNotAProjectFile()
    {
        var result = await CreateBackend().ExecuteAsync(
            "inspect", Args(new { project = Path.Combine(_sourceDirectory, "Demo.notes.txt"), dest = NewDest("copy") }));

        Assert.False(result.Success);
        Assert.Equal("project_not_project_file", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_RejectsDestOverlappingTheSource()
    {
        var result = await CreateBackend().ExecuteAsync(
            "inspect", Args(new { project = _sourceProject, dest = Path.Combine(_sourceDirectory, "work") }));

        Assert.False(result.Success);
        Assert.Equal("path_rejected", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_RejectsDestOutsideTheWorkspace()
    {
        var result = await CreateBackend().ExecuteAsync(
            "inspect", Args(new { project = _sourceProject, dest = Path.Combine(_root, "escape") }));

        Assert.False(result.Success);
        Assert.Equal("path_rejected", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_NeverOverwritesAnExistingDest()
    {
        var dest = NewDest("existing");
        Directory.CreateDirectory(dest);
        var marker = Path.Combine(dest, "keep.txt");
        File.WriteAllText(marker, "keep", new UTF8Encoding(false));

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs(dest));

        Assert.False(result.Success);
        Assert.Equal("path_rejected", result.Code);
        Assert.Equal("keep", File.ReadAllText(marker));
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_RejectsUnknownArguments()
    {
        var result = await CreateBackend().ExecuteAsync("inspect", Args(new
        {
            project = _sourceProject,
            dest = NewDest("copy"),
            installDir = @"C:\Program Files\Inovance",
        }));

        Assert.False(result.Success);
        Assert.Equal("invalid_arguments", result.Code);
        Assert.Empty(_runner.Requests);
    }

    // ------------------------------------------------------------------ working copy policy

    [Fact]
    public async Task Execute_Inspect_CopiesOnlyTheSourceFolderAndHandsTheIdeTheWorkingCopy()
    {
        UseSuccessfulDriver();
        var sourceHashBefore = Sha256File(_sourceProject);
        var dest = NewDest("copy");
        var workingProject = Path.Combine(dest, "Demo.project");

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs(dest));

        Assert.True(result.Success, result.Message);

        var request = Assert.Single(_runner.Requests);
        Assert.Equal(Path.GetFullPath(_exePath), request.ExecutablePath);
        Assert.Equal(
            new[] { "--noUI", "--noConsole", $"--profile={Profile}", $"--runscript={Path.GetFullPath(_driverPath)}" },
            request.Arguments);
        Assert.Equal(dest, request.WorkingDirectory);
        Assert.Null(request.StandardInput);
        Assert.Equal(TimeSpan.FromSeconds(5), request.Timeout);
        Assert.StartsWith(dest, RequestPath(request));
        Assert.StartsWith(dest, ResultPath(request));

        // The IDE only ever sees the working copy: no source path is serialized into the request.
        var requestJson = File.ReadAllText(RequestPath(request));
        var (operation, projectPath, _) = ReadRequest(request);
        Assert.Equal("inspect", operation);
        Assert.Equal(workingProject, projectPath);
        Assert.DoesNotContain(_sourceProject.Replace("\\", "\\\\"), requestJson);
        Assert.DoesNotContain(_sourceDirectory.Replace("\\", "\\\\"), requestJson);

        // Working-copy content: project + sibling file copied, the nested state root excluded.
        Assert.True(File.Exists(workingProject));
        Assert.True(File.Exists(Path.Combine(dest, "Demo.notes.txt")));
        Assert.False(Directory.Exists(Path.Combine(dest, "state")));
        Assert.False(File.Exists(Path.Combine(dest, "state", "jobs.json")));

        // The source tree is byte-identical afterwards.
        Assert.Equal(sourceHashBefore, Sha256File(_sourceProject));
        Assert.True(File.Exists(Path.Combine(_stateRoot, "jobs.json")));

        var data = result.Data!.Value;
        Assert.True(data.GetProperty("sourceUnchanged").GetBoolean());
        Assert.True(data.GetProperty("ideLaunched").GetBoolean());
        Assert.Equal(2, data.GetProperty("copiedFiles").GetInt32());
        Assert.False(result.NativeCompiled);
    }

    [Fact]
    public async Task Execute_SourceModifiedDuringTheRun_IsRejected()
    {
        _runner.Handler = (request, _) =>
        {
            File.WriteAllText(_sourceProject, "TAMPERED", new UTF8Encoding(false));
            WriteResult(request, new
            {
                success = true,
                code = "ok",
                message = "ok",
                data = new { operation = "inspect", projectPath = ReadRequest(request).ProjectPath, version = ExpectedVersion },
            });
            return Task.FromResult(new ReuseProcessResult(0, string.Empty, string.Empty));
        };

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("source_changed", result.Code);
        Assert.False(result.Data!.Value.GetProperty("sourceUnchanged").GetBoolean());
    }

    // ------------------------------------------------------------------ set_pou_code hash gate

    [Fact]
    public async Task Execute_SetPouCode_RequiresExpectedHash()
    {
        var result = await CreateBackend().ExecuteAsync("set_pou_code", Args(new
        {
            project = _sourceProject,
            dest = NewDest("copy"),
            pouPath = "Device/PLC/Application/MAIN",
            implementation = "x := 1;",
        }));

        Assert.False(result.Success);
        Assert.Equal("expected_hash_required", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_SetPouCode_RejectsMalformedExpectedHash()
    {
        var result = await CreateBackend().ExecuteAsync("set_pou_code", Args(new
        {
            project = _sourceProject,
            dest = NewDest("copy"),
            pouPath = "Device/PLC/Application/MAIN",
            implementation = "x := 1;",
            expectedHash = "not-a-sha256",
        }));

        Assert.False(result.Success);
        Assert.Equal("expected_hash_invalid", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_SetPouCode_RequiresABody()
    {
        var result = await CreateBackend().ExecuteAsync("set_pou_code", Args(new
        {
            project = _sourceProject,
            dest = NewDest("copy"),
            pouPath = "Device/PLC/Application/MAIN",
            expectedHash = new string('b', 64),
        }));

        Assert.False(result.Success);
        Assert.Equal("pou_code_required", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_SetPouCode_ForwardsPouPathBodyAndHash()
    {
        UseSuccessfulDriver();
        var expectedHash = new string('b', 64);

        var result = await CreateBackend().ExecuteAsync("set_pou_code", Args(new
        {
            project = _sourceProject,
            dest = NewDest("copy"),
            pouPath = "Device/PLC/Application/MAIN",
            declaration = "PROGRAM MAIN\nVAR\n  x : INT;\nEND_VAR",
            implementation = "x := 1;",
            expectedHash,
        }));

        Assert.True(result.Success, result.Message);
        var (operation, _, arguments) = ReadRequest(Assert.Single(_runner.Requests));
        Assert.Equal("set_pou_code", operation);
        Assert.Equal("Device/PLC/Application/MAIN", arguments.GetProperty("pouPath").GetString());
        Assert.Equal("x := 1;", arguments.GetProperty("implementation").GetString());
        Assert.Equal(expectedHash, arguments.GetProperty("expectedHash").GetString());
        Assert.Contains("PROGRAM MAIN", arguments.GetProperty("declaration").GetString());
    }

    // ------------------------------------------------------------------ compile evidence

    [Fact]
    public async Task Execute_Compile_WithErrorDiagnostics_IsNotSuccess()
    {
        UseSuccessfulDriverWithData((_, projectPath) => new
        {
            operation = "compile",
            projectPath,
            version = ExpectedVersion,
            completionObserved = true,
            diagnosticsComplete = true,
            errorCount = 1,
            diagnostics = new[]
            {
                new { severity = "error", message = "C0032: type not found", file = "MAIN.st", line = 12, rawDiagnostic = "C0032" },
            },
            artifacts = Array.Empty<object>(),
        }, nativeCompiled: true);

        var result = await CreateBackend().ExecuteAsync("compile", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("compile_failed", result.Code);
        Assert.False(result.NativeCompiled);
        Assert.False(result.OutcomeUnknown);
        Assert.Equal(1, result.Data!.Value.GetProperty("evidence").GetProperty("errorCount").GetInt32());
    }

    [Fact]
    public async Task Execute_Compile_WithoutCompletionEvidence_IsNotSuccess()
    {
        UseSuccessfulDriverWithData((_, projectPath) => new
        {
            operation = "compile",
            projectPath,
            version = ExpectedVersion,
            completionObserved = false,
            diagnosticsComplete = false,
            errorCount = 0,
            diagnostics = Array.Empty<object>(),
            artifacts = Array.Empty<object>(),
        }, nativeCompiled: true);

        var result = await CreateBackend().ExecuteAsync("compile", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("compile_evidence_unverified", result.Code);
        Assert.True(result.OutcomeUnknown);
        Assert.False(result.NativeCompiled);
    }

    [Fact]
    public async Task Execute_Compile_WithUnknownSeverity_IsNotSuccess()
    {
        UseSuccessfulDriverWithData((_, projectPath) => new
        {
            operation = "compile",
            projectPath,
            version = ExpectedVersion,
            completionObserved = true,
            diagnosticsComplete = true,
            errorCount = 0,
            diagnostics = new[] { new { severity = "catastrophic", message = "?", file = "MAIN.st", line = 1 } },
            artifacts = Array.Empty<object>(),
        }, nativeCompiled: true);

        var result = await CreateBackend().ExecuteAsync("compile", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("compile_evidence_unverified", result.Code);
        Assert.False(result.NativeCompiled);
    }

    [Fact]
    public async Task Execute_Compile_WithVerifiedArtifact_ReportsNativeCompiled()
    {
        UseSuccessfulDriverWithData((request, projectPath) =>
        {
            var artifactFull = Path.Combine(Path.GetDirectoryName(ResultPath(request))!, "compile", "output.app");
            Directory.CreateDirectory(Path.GetDirectoryName(artifactFull)!);
            File.WriteAllBytes(artifactFull, new byte[] { 0x50, 0x4C, 0x43, 0x4D, 0x01 });

            return new
            {
                operation = "compile",
                projectPath,
                version = ExpectedVersion,
                completionObserved = true,
                diagnosticsComplete = true,
                errorCount = 0,
                diagnostics = Array.Empty<object>(),
                artifacts = new[]
                {
                    new
                    {
                        relativePath = "compile/output.app",
                        length = new FileInfo(artifactFull).Length,
                        sha256 = Sha256File(artifactFull),
                    },
                },
            };
        }, nativeCompiled: true);

        var result = await CreateBackend().ExecuteAsync("compile", InspectArgs());

        Assert.True(result.Success, result.Message);
        Assert.True(result.NativeCompiled);
        Assert.False(result.OutcomeUnknown);
        var evidence = result.Data!.Value.GetProperty("evidence");
        Assert.True(evidence.GetProperty("success").GetBoolean());
        Assert.Equal(1, evidence.GetProperty("artifacts").GetArrayLength());
    }

    [Fact]
    public async Task Execute_Compile_WithWrongArtifactHash_IsNotSuccess()
    {
        UseSuccessfulDriverWithData((request, projectPath) =>
        {
            var artifactFull = Path.Combine(Path.GetDirectoryName(ResultPath(request))!, "compile", "output.app");
            Directory.CreateDirectory(Path.GetDirectoryName(artifactFull)!);
            File.WriteAllBytes(artifactFull, new byte[] { 0x50, 0x4C, 0x43, 0x4D, 0x01 });

            return new
            {
                operation = "compile",
                projectPath,
                version = ExpectedVersion,
                completionObserved = true,
                diagnosticsComplete = true,
                errorCount = 0,
                diagnostics = Array.Empty<object>(),
                artifacts = new[]
                {
                    new
                    {
                        relativePath = "compile/output.app",
                        length = new FileInfo(artifactFull).Length,
                        sha256 = new string('c', 64),
                    },
                },
            };
        }, nativeCompiled: true);

        var result = await CreateBackend().ExecuteAsync("compile", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("compile_evidence_unverified", result.Code);
        Assert.False(result.NativeCompiled);
    }

    [Fact]
    public async Task Execute_NonCompileOperation_NeverClaimsNativeCompiled()
    {
        UseSuccessfulDriver(nativeCompiled: true);

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs());

        Assert.True(result.Success, result.Message);
        Assert.False(result.NativeCompiled);
    }

    // ------------------------------------------------------------------ process outcomes

    [Fact]
    public async Task Execute_Timeout_IsOutcomeUnknownAndNotRetried()
    {
        _runner.Handler = (_, _) => Task.FromResult(new ReuseProcessResult(null, string.Empty, string.Empty, TimedOut: true));

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("outcome_unknown", result.Code);
        Assert.True(result.OutcomeUnknown);
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task Execute_TimeoutThatChangesSource_IsUnknownAndReportsSourceMismatch()
    {
        _runner.Handler = (_, _) =>
        {
            File.WriteAllText(_sourceProject, "source changed during timed out run\n", new UTF8Encoding(false));
            return Task.FromResult(new ReuseProcessResult(null, string.Empty, string.Empty, TimedOut: true));
        };

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("source_changed", result.Code);
        Assert.True(result.OutcomeUnknown);
        Assert.False(result.Data!.Value.GetProperty("sourceUnchanged").GetBoolean());
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task Execute_OutputLimit_IsOutcomeUnknownAndNotRetried()
    {
        _runner.Handler = (_, _) => Task.FromResult(
            new ReuseProcessResult(0, new string('x', 100), string.Empty, OutputLimitExceeded: true));

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("outcome_unknown", result.Code);
        Assert.True(result.OutcomeUnknown);
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task Execute_MissingResultFile_IsNotSuccess()
    {
        _runner.Handler = (_, _) => Task.FromResult(new ReuseProcessResult(0, string.Empty, "driver wrote nothing"));

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("result_missing", result.Code);
        Assert.True(result.OutcomeUnknown);
        Assert.Contains("driver wrote nothing", result.Message);
    }

    [Fact]
    public async Task Execute_MalformedResultFile_IsNotSuccess()
    {
        _runner.Handler = (request, _) =>
        {
            WriteRawResult(request, Encoding.UTF8.GetBytes("{\"success\": tru"));
            return Task.FromResult(new ReuseProcessResult(0, string.Empty, string.Empty));
        };

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("result_malformed", result.Code);
        Assert.True(result.OutcomeUnknown);
    }

    [Fact]
    public async Task Execute_InvalidUtf8ResultFile_IsNotSuccess()
    {
        _runner.Handler = (request, _) =>
        {
            WriteRawResult(request, new byte[] { 0x7B, 0xFF, 0xFE, 0x7D });
            return Task.FromResult(new ReuseProcessResult(0, string.Empty, string.Empty));
        };

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("result_invalid_utf8", result.Code);
        Assert.True(result.OutcomeUnknown);
    }

    [Fact]
    public async Task Execute_OversizedResultFile_IsNotSuccess()
    {
        var config = CreateConfig();
        config.MaxOutputBytes = 512;

        _runner.Handler = (request, _) =>
        {
            WriteResult(request, new
            {
                success = true,
                code = "ok",
                message = new string('y', 4096),
                data = new { operation = "inspect", projectPath = ReadRequest(request).ProjectPath, version = ExpectedVersion },
            });
            return Task.FromResult(new ReuseProcessResult(0, string.Empty, string.Empty));
        };

        var result = await CreateBackend(config).ExecuteAsync("inspect", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("result_too_large", result.Code);
        Assert.True(result.OutcomeUnknown);
    }

    [Fact]
    public async Task Execute_ExitCodeMismatch_IsNotSuccess()
    {
        UseSuccessfulDriver(exitCode: 3);

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("exit_status_mismatch", result.Code);
        Assert.True(result.OutcomeUnknown);
    }

    [Fact]
    public async Task Execute_DriverFailure_IsPropagatedVerbatim()
    {
        _runner.Handler = (request, _) =>
        {
            WriteResult(request, new
            {
                success = false,
                code = "pou_not_found",
                message = "POU path not found",
                outcomeUnknown = false,
                nativeCompiled = false,
                data = new { operation = "read_pou" },
            });
            return Task.FromResult(new ReuseProcessResult(1, string.Empty, string.Empty));
        };

        var result = await CreateBackend().ExecuteAsync("read_pou", Args(new
        {
            project = _sourceProject,
            dest = NewDest("copy"),
            pouPath = "Device/PLC/Application/MISSING",
        }));

        Assert.False(result.Success);
        Assert.Equal("pou_not_found", result.Code);
        Assert.Equal("POU path not found", result.Message);
        Assert.False(result.OutcomeUnknown);
        Assert.False(result.NativeCompiled);
    }

    [Fact]
    public async Task Execute_ResultPointingAtTheSourceProject_IsRejected()
    {
        _runner.Handler = (request, _) =>
        {
            WriteResult(request, new
            {
                success = true,
                code = "ok",
                message = "ok",
                data = new { operation = "inspect", projectPath = _sourceProject, version = ExpectedVersion },
            });
            return Task.FromResult(new ReuseProcessResult(0, string.Empty, string.Empty));
        };

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("result_project_mismatch", result.Code);
        Assert.True(result.OutcomeUnknown);
    }

    [Fact]
    public async Task Execute_ResultWithoutVersionEvidence_IsRejected()
    {
        UseSuccessfulDriverWithData((_, projectPath) => new { operation = "inspect", projectPath });

        var result = await CreateBackend().ExecuteAsync("inspect", InspectArgs());

        Assert.False(result.Success);
        Assert.Equal("result_version_evidence_missing", result.Code);
    }

    [Fact]
    public async Task Execute_Cancellation_PropagatesAndRecordsSourceMismatch()
    {
        _runner.Handler = (_, cancellationToken) =>
        {
            File.WriteAllText(_sourceProject, "source changed during cancelled run\n", new UTF8Encoding(false));
            throw new OperationCanceledException(cancellationToken);
        };
        var dest = NewDest("copy-cancel");

        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateBackend().ExecuteAsync("inspect", InspectArgs(dest)));

        Assert.Equal(false, cancellation.Data["InoProShop.SourceUnchanged"]);
        Assert.NotNull(cancellation.Data["InoProShop.SourceIntegrity"]);
        Assert.False(Directory.Exists(dest));
        Assert.Single(_runner.Requests);
    }

    // ------------------------------------------------------------------ export path containment

    [Fact]
    public async Task Execute_Export_RejectsOutputPathTraversal()
    {
        var result = await CreateBackend().ExecuteAsync("export", Args(new
        {
            project = _sourceProject,
            dest = NewDest("copy"),
            outputPath = "../escape.plcopen.xml",
        }));

        Assert.False(result.Success);
        Assert.Equal("path_rejected", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_Export_RejectsOutputPathOutsideTheWorkingCopy()
    {
        var result = await CreateBackend().ExecuteAsync("export", Args(new
        {
            project = _sourceProject,
            dest = NewDest("copy"),
            outputPath = Path.Combine(_root, "escape.plcopen.xml"),
        }));

        Assert.False(result.Success);
        Assert.Equal("path_rejected", result.Code);
        Assert.Empty(_runner.Requests);
    }

    [Fact]
    public async Task Execute_Export_ForwardsAResolvedWorkingCopyPath()
    {
        UseSuccessfulDriver();
        var dest = NewDest("copy");

        var result = await CreateBackend().ExecuteAsync("export", Args(new
        {
            project = _sourceProject,
            dest,
            outputPath = "export/project.plcopen.xml",
        }));

        Assert.True(result.Success, result.Message);
        var (operation, _, arguments) = ReadRequest(Assert.Single(_runner.Requests));
        Assert.Equal("export", operation);
        var outputPath = arguments.GetProperty("outputPath").GetString()!;
        Assert.True(Path.IsPathFullyQualified(outputPath));
        Assert.StartsWith(dest, outputPath);
        Assert.EndsWith("project.plcopen.xml", outputPath);
    }
}
