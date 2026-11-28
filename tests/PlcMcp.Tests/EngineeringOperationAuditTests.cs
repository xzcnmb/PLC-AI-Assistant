using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using PlcMcp.Adapters;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Runtime.Governance;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

public sealed class EngineeringOperationAuditTests : IDisposable
{
    private delegate Task<object> ExecuteAudit(string operation, JsonElement args, CancellationToken ct,
        IAuditLog audit, Func<JsonElement, CancellationToken, Task<object>> handler);
    private static readonly ExecuteAudit Execute = typeof(McpToolRouter).Assembly
        .GetType("PlcMcp.Server.Mcp.EngineeringOperationAudit", throwOnError: true)!
        .GetMethod("ExecuteAsync", BindingFlags.Public | BindingFlags.Static)!.CreateDelegate<ExecuteAudit>();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "plcmcp_operation_audit_" + Guid.NewGuid().ToString("N"));
    private string LogPath => Path.Combine(_root, "audit.jsonl");
    private FileAuditLog Log() => new(LogPath);

    [Fact]
    public async Task Success_returns_the_original_result_and_records_verifiable_input_and_output_hashes()
    {
        var audit = Log();
        JsonElement args = Args();
        object result = new { status = "generated", expandedProject = new { projectId = "revision", schemaVersion = "1.0" }, promptVersion = "requirements-v3", source = "secret-generated-code" };
        object returned = await Execute("generate_st", args, CancellationToken.None, audit, (input, _) =>
        {
            Assert.Equal(args.GetRawText(), input.GetRawText());
            return Task.FromResult(result);
        });

        Assert.Same(result, returned);
        var records = await audit.ReadAllAsync();
        Assert.Equal(new[] { "engineering_operation_requested", "engineering_operation_completed" }, records.Select(record => record.EventType));
        using var requested = JsonDocument.Parse(records[0].DetailsJson);
        using var completed = JsonDocument.Parse(records[1].DetailsJson);
        Assert.Equal(JsonValueKind.Object, requested.RootElement.ValueKind);
        Assert.Equal(JsonValueKind.Object, completed.RootElement.ValueKind);
        Assert.Equal("source-project", records[0].TargetId);
        Assert.Equal("revision", records[1].TargetId);
        Assert.Equal(Hash(args), requested.RootElement.GetProperty("inputSha256").GetString());
        Assert.Equal(Hash(result), completed.RootElement.GetProperty("outputSha256").GetString());
        Assert.Equal("1.0", completed.RootElement.GetProperty("schemaVersion").GetString());
        Assert.Equal("requirements-v3", completed.RootElement.GetProperty("promptVersion").GetString());
        Assert.Equal(requested.RootElement.GetProperty("invocationId").GetString(), completed.RootElement.GetProperty("invocationId").GetString());
        Assert.False(completed.RootElement.GetProperty("isVendorNative").GetBoolean());
        Assert.Equal("not_run", completed.RootElement.GetProperty("vendorCompile").GetString());
        Assert.True((await new FileAuditLog(LogPath).VerifyChainAsync()).IsValid);
        string persisted = await File.ReadAllTextAsync(LogPath);
        Assert.DoesNotContain("secret-request-source", persisted);
        Assert.DoesNotContain("secret-api-key", persisted);
        Assert.DoesNotContain("secret-generated-code", persisted);
    }

    [Fact]
    public async Task Corrupted_real_audit_blocks_the_handler_before_any_mutation()
    {
        var audit = Log();
        await File.WriteAllTextAsync(LogPath, "corrupted audit line\n");
        bool called = false;
        await Assert.ThrowsAsync<AuditLogCorruptedException>(() => Execute("create_project", Args(), CancellationToken.None, audit,
            (_, _) => { called = true; return Task.FromResult<object>(new { status = "draft" }); }));
        Assert.False(called);
        Assert.Equal("corrupted audit line\n", await File.ReadAllTextAsync(LogPath));
    }

    [Fact]
    public async Task Handler_error_is_preserved_and_only_sanitized_failure_metadata_is_recorded()
    {
        var audit = Log();
        var expected = new InvalidOperationException("secret-exception-message");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => Execute("generate_ladder", Args(), CancellationToken.None, audit,
            (_, _) => Task.FromException<object>(expected)));
        Assert.Same(expected, thrown);
        var records = await audit.ReadAllAsync();
        Assert.Equal(2, records.Count);
        Assert.Equal("engineering_operation_failed", records[1].EventType);
        using var details = JsonDocument.Parse(records[1].DetailsJson);
        Assert.Equal("handler_failed", details.RootElement.GetProperty("failureKind").GetString());
        Assert.False(details.RootElement.GetProperty("handlerReturned").GetBoolean());
        Assert.Equal(JsonValueKind.Null, details.RootElement.GetProperty("outputSha256").ValueKind);
        Assert.DoesNotContain("secret-exception-message", await File.ReadAllTextAsync(LogPath));
        Assert.True((await audit.VerifyChainAsync()).IsValid);
    }

    [Fact]
    public async Task Failure_record_error_does_not_replace_the_original_handler_exception()
    {
        var audit = new InterceptedAudit(Log(), eventType => eventType.EndsWith("_failed", StringComparison.Ordinal) ? new IOException("private-audit-error") : null);
        var expected = new InvalidOperationException("private-handler-error");
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => Execute("run_tests", Args(), CancellationToken.None, audit,
            (_, _) => Task.FromException<object>(expected)));
        Assert.Same(expected, thrown);
        Assert.Equal(typeof(IOException).FullName, thrown.Data["EngineeringOperationAudit.FailureRecordErrorType"]);
        Assert.Single(await audit.ReadAllAsync());
        Assert.DoesNotContain("private-audit-error", await File.ReadAllTextAsync(LogPath));
    }

    [Fact]
    public async Task Terminal_audit_failure_is_an_error_even_when_the_handler_returned()
    {
        var expected = new IOException("terminal audit unavailable");
        var audit = new InterceptedAudit(Log(), eventType => eventType.EndsWith("_completed", StringComparison.Ordinal) ? expected : null);
        bool called = false;
        var thrown = await Assert.ThrowsAsync<IOException>(() => Execute("export", Args(), CancellationToken.None, audit,
            (_, _) => { called = true; return Task.FromResult<object>(new { status = "exported" }); }));
        Assert.True(called);
        Assert.Same(expected, thrown);
        var records = await audit.ReadAllAsync();
        Assert.Equal(2, records.Count);
        Assert.Equal("engineering_operation_failed", records[1].EventType);
        using var details = JsonDocument.Parse(records[1].DetailsJson);
        Assert.True(details.RootElement.GetProperty("handlerReturned").GetBoolean());
        Assert.Equal("completion_failed", details.RootElement.GetProperty("failureKind").GetString());
    }

    [Fact]
    public async Task Cancellation_after_request_still_records_failure_with_an_uncancelled_token()
    {
        var audit = Log();
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Execute("render_ladder", Args(), cts.Token, audit,
            (_, token) => { cts.Cancel(); return Task.FromCanceled<object>(token); }));
        var records = await audit.ReadAllAsync();
        Assert.Equal(2, records.Count);
        using var failure = JsonDocument.Parse(records[1].DetailsJson);
        Assert.Equal("cancelled", failure.RootElement.GetProperty("status").GetString());
        Assert.True((await audit.VerifyChainAsync()).IsValid);
    }

    [Fact]
    public async Task Precancelled_request_does_not_call_the_handler_or_start_audit()
    {
        var audit = Log();
        bool called = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Execute("create_project", Args(), new CancellationToken(true), audit,
            (_, _) => { called = true; return Task.FromResult<object>(new { status = "draft" }); }));
        Assert.False(called);
        Assert.Empty(await audit.ReadAllAsync());
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("not_generated")]
    [InlineData("unsupported")]
    [InlineData("not_exported")]
    [InlineData("conflict")]
    public async Task Returned_failure_is_a_failed_audit_event_without_changing_the_result(string status)
    {
        var audit = Log();
        object result = new { status };
        Assert.Same(result, await Execute("generate_ladder", Args(), CancellationToken.None, audit, (_, _) => Task.FromResult(result)));
        var failedRecord = (await audit.ReadAllAsync())[1];
        Assert.Equal("engineering_operation_failed", failedRecord.EventType);
        using var details = JsonDocument.Parse(failedRecord.DetailsJson);
        Assert.Equal(JsonValueKind.Object, details.RootElement.ValueKind);
        Assert.Equal(status, details.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Failed_simulation_is_not_journalled_as_success()
    {
        var audit = Log();
        object result = new { status = "simulated", result = new { passed = false } };
        await Execute("run_tests", Args(), CancellationToken.None, audit, (_, _) => Task.FromResult(result));
        var completed = (await audit.ReadAllAsync())[1];
        Assert.Equal("engineering_operation_failed", completed.EventType);
        using var details = JsonDocument.Parse(completed.DetailsJson);
        Assert.Equal(Hash(result), details.RootElement.GetProperty("outputSha256").GetString());
    }

    [Theory]
    [InlineData("""{"irValidated":false,"diagnostics":[],"svgPreview":{"status":"not_generated"}}""")]
    [InlineData("""{"irValidated":false,"diagnostics":[],"svgPreview":{"status":"not_requested"}}""")]
    [InlineData("""{"irValidated":true,"svgPreview":{"status":"not_generated","diagnostics":[]}}""")]
    [InlineData("""{"irValidated":true,"svgPreview":{"status":"generated","persistenceStatus":"failed","diagnostics":[]}}""")]
    [InlineData("""{"irValidated":true,"svgPreview":{"status":"generated","diagnostics":[{"severity":"error"}]}}""")]
    [InlineData("""{"status":"passed","result":{"passed":true},"simulationResultPersistence":{"status":"failed","persisted":false}}""")]
    [InlineData("""{"status":"passed","result":{"passed":true},"simulationReport":{"status":"not_generated","persistenceStatus":"not_generated","diagnostics":[]}}""")]
    [InlineData("""{"status":"passed","result":{"passed":true},"simulationReport":{"status":"generated","persistenceStatus":"failed","diagnostics":[]}}""")]
    public async Task Validation_preview_and_persistence_failures_are_failed_audit_events(string response)
    {
        var audit = Log();
        object result = JsonSerializer.Deserialize<JsonElement>(response);
        Assert.Same(result, await Execute("render_ladder", Args(), CancellationToken.None, audit, (_, _) => Task.FromResult(result)));
        var failedRecord = (await audit.ReadAllAsync())[1];
        Assert.Equal("engineering_operation_failed", failedRecord.EventType);
        using var details = JsonDocument.Parse(failedRecord.DetailsJson);
        Assert.Equal("failed", details.RootElement.GetProperty("status").GetString());
        Assert.Equal(Hash(result), details.RootElement.GetProperty("outputSha256").GetString());
    }

    [Theory]
    [InlineData(true, "ERROR")]
    [InlineData(false, "error")]
    [InlineData(true, "Error")]
    public async Task Passed_simulation_with_top_or_result_error_diagnostic_is_failed(bool topLevel, string severity)
    {
        var audit = Log();
        object[] errors = [new { code = "E_ARTIFACT_WRITE", severity }];
        object result = new
        {
            status = "passed", result = new { passed = true, diagnostics = topLevel ? Array.Empty<object>() : errors },
            diagnostics = topLevel ? errors : Array.Empty<object>()
        };
        Assert.Same(result, await Execute("run_tests", Args(), CancellationToken.None, audit, (_, _) => Task.FromResult(result)));
        Assert.Equal("engineering_operation_failed", (await audit.ReadAllAsync())[1].EventType);
    }

    [Theory]
    [InlineData("Warning")]
    [InlineData("warning")]
    [InlineData("WARNING")]
    public async Task Warnings_with_successful_simulation_and_report_remain_completed(string severity)
    {
        var audit = Log();
        var warnings = new[] { new { severity } };
        object result = new
        {
            status = "passed", result = new { passed = true, diagnostics = warnings }, diagnostics = warnings,
            simulationResultPersistence = new { status = "not_requested" },
            simulationReport = new { status = "generated", persistenceStatus = "persisted", diagnostics = warnings }
        };
        Assert.Same(result, await Execute("run_tests", Args(), CancellationToken.None, audit, (_, _) => Task.FromResult(result)));
        Assert.Equal("engineering_operation_completed", (await audit.ReadAllAsync())[1].EventType);
    }

    [Fact]
    public async Task Successful_preview_with_warnings_and_unrequested_persistence_remains_completed()
    {
        var audit = Log();
        object result = new
        {
            irValidated = true, diagnostics = new[] { new { severity = "Warning" } },
            svgPreview = new { status = "generated", persistenceStatus = "not_requested", diagnostics = new[] { new { severity = "warning" } } }
        };
        Assert.Same(result, await Execute("render_ladder", Args(), CancellationToken.None, audit, (_, _) => Task.FromResult(result)));
        Assert.Equal("engineering_operation_completed", (await audit.ReadAllAsync())[1].EventType);
    }

    [Fact]
    public async Task Unrelated_project_fields_are_not_recursively_interpreted_as_operation_failures()
    {
        var audit = Log();
        object result = new
        {
            status = "generated", project = new { diagnostics = new[] { new { severity = "Error" } }, metadata = new { status = "failed" } }
        };
        await Execute("generate_ladder", Args(), CancellationToken.None, audit, (_, _) => Task.FromResult(result));
        Assert.Equal("engineering_operation_completed", (await audit.ReadAllAsync())[1].EventType);
    }

    [Fact]
    public async Task Malformed_payload_and_unknown_status_cannot_inject_unbounded_metadata()
    {
        var audit = Log();
        JsonElement args = JsonSerializer.SerializeToElement(new { payload = "not JSON secret-source", projectId = new string('p', 129) });
        object result = new { status = "secret-status-not-allowed", promptVersion = "secret version with spaces", schemaVersion = new string('v', 65) };
        await Execute("generate_st", args, CancellationToken.None, audit, (_, _) => Task.FromResult(result));
        var records = await audit.ReadAllAsync();
        Assert.All(records, record => Assert.Equal("engineering", record.TargetId));
        using var details = JsonDocument.Parse(records[1].DetailsJson);
        Assert.Equal("returned", details.RootElement.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, details.RootElement.GetProperty("schemaVersion").ValueKind);
        Assert.Equal(JsonValueKind.Null, details.RootElement.GetProperty("promptVersion").ValueKind);
        string persisted = await File.ReadAllTextAsync(LogPath);
        Assert.DoesNotContain("secret-source", persisted);
        Assert.DoesNotContain("secret-status", persisted);
        Assert.DoesNotContain("secret version", persisted);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Real_render_reference_audit_retains_project_for_object_and_string_payload_on_success_and_failure(bool serializedReference, bool artifactExists)
    {
        var services = new ServerGovernanceServices(_root);
        var project = new EngineeringProject
        {
            ProjectId = "render-source", Name = "private-render-project-name",
            Variables = [new EngineeringVariable { Symbol = "Run", DataType = PlcDataType.Bool }]
        };
        services.EngineeringProjects.SaveProject(project);
        var program = new LadderProgram
        {
            ProgramId = "MAIN", Networks = [new LadderNetwork
            {
                Id = "N1", Nodes =
                [
                    new LadderNode { Id = "rail", Kind = LadderElementKind.PowerRailLeft },
                    new LadderNode { Id = "coil", Kind = LadderElementKind.OutputCoil, Variable = "Run" },
                    new LadderNode { Id = "end", Kind = LadderElementKind.PowerRailRight }
                ],
                Connections =
                [
                    new LadderConnection("c1", "rail", "out", "coil", "in"),
                    new LadderConnection("c2", "coil", "out", "end", "in")
                ]
            }]
        };
        string artifactId = artifactExists
            ? services.EngineeringProjects.SaveGeneratedArtifact(project, "ladder", EngineeringJson.Serialize(program)).ArtifactId
            : "generated-ladder-" + new string('0', 64);
        object reference = new { projectId = project.ProjectId, programArtifactId = artifactId };
        object arguments = new { schema = "ladder", payload = serializedReference ? (object)JsonSerializer.Serialize(reference) : reference };
        await using var router = new McpToolRouter(DefaultPlcComposition.Create(), services);
        var server = new McpServer(router);
        using var output = new StringWriter();
        using var error = new StringWriter();
        await server.ProcessLineAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new { name = "plc_engineering_render_ladder", arguments }
        }), output, error);
        using JsonDocument response = JsonDocument.Parse(output.ToString());
        Assert.Equal(artifactExists, response.RootElement.GetProperty("result").GetProperty("irValidated").GetBoolean());

        var records = await services.Audit.ReadAllAsync();
        Assert.Equal(2, records.Count);
        Assert.Equal("engineering_operation_requested", records[0].EventType);
        Assert.Equal(artifactExists ? "engineering_operation_completed" : "engineering_operation_failed", records[1].EventType);
        Assert.All(records, record =>
        {
            Assert.Equal(project.ProjectId, record.TargetId);
            using JsonDocument details = JsonDocument.Parse(record.DetailsJson);
            Assert.Equal(project.ProjectId, details.RootElement.GetProperty("projectId").GetString());
            Assert.Equal("plc_engineering_render_ladder", details.RootElement.GetProperty("operation").GetString());
            Assert.Equal(Hash(arguments), details.RootElement.GetProperty("inputSha256").GetString());
        });
        Assert.True((await services.Audit.VerifyChainAsync()).IsValid);
        string persisted = await File.ReadAllTextAsync(LogPath);
        Assert.DoesNotContain("private-render-project-name", persisted, StringComparison.Ordinal);
        Assert.DoesNotContain("programArtifactId", persisted, StringComparison.Ordinal);
        Assert.DoesNotContain("<svg", persisted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Object_metadata_obeys_the_same_payload_size_bound_as_string_metadata()
    {
        var audit = Log();
        JsonElement arguments = JsonSerializer.SerializeToElement(new
        {
            payload = new { projectId = "must-not-be-used", padding = new string('x', 131_073) }
        });

        await Execute("render_ladder", arguments, CancellationToken.None, audit,
            (_, _) => Task.FromResult<object>(new { status = "invalid" }));

        Assert.All(await audit.ReadAllAsync(), record => Assert.Equal("engineering", record.TargetId));
        Assert.DoesNotContain("must-not-be-used", await File.ReadAllTextAsync(LogPath), StringComparison.Ordinal);
    }

    private static JsonElement Args() => JsonSerializer.SerializeToElement(new
    {
        payload = """{"project":{"projectId":"source-project","schemaVersion":"1.0"},"sourceText":"secret-request-source","apiKey":"secret-api-key"}"""
    });

    private static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, JsonRpc.SerializerOptions))).ToLowerInvariant();

    public void Dispose()
    {
        string prefix = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        Assert.StartsWith(prefix + "plcmcp_operation_audit_", Path.GetFullPath(_root), StringComparison.OrdinalIgnoreCase);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class InterceptedAudit(IAuditLog inner, Func<string, Exception?> failure) : IAuditLog
    {
        public ValueTask<AuditRecord> AppendAsync(string eventType, string targetId, string operatorId, string action,
            object details, CancellationToken cancellationToken = default)
            => failure(eventType) is { } error ? ValueTask.FromException<AuditRecord>(error)
                : inner.AppendAsync(eventType, targetId, operatorId, action, details, cancellationToken);
        public ValueTask<IReadOnlyList<AuditRecord>> ReadAllAsync(CancellationToken cancellationToken = default) => inner.ReadAllAsync(cancellationToken);
        public ValueTask<AuditVerificationResult> VerifyChainAsync(CancellationToken cancellationToken = default) => inner.VerifyChainAsync(cancellationToken);
    }
}
