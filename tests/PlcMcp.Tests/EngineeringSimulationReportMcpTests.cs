using System.Text.Json;
using PlcMcp.Adapters;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Testing.Reporting;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

public sealed class EngineeringSimulationReportMcpTests
{
    private const string PassingSimulationPayload = """
{"program":{"schemaVersion":"1.0","programId":"MAIN","networks":[{"id":"N001","nodes":[{"id":"railL","kind":"PowerRailLeft","ports":[{"id":"out","direction":"out"}]},{"id":"contact","kind":"NormallyOpenContact","variable":"Start","ports":[{"id":"in","direction":"in"},{"id":"out","direction":"out"}]},{"id":"coil","kind":"OutputCoil","variable":"Run","ports":[{"id":"in","direction":"in"},{"id":"out","direction":"out"}]},{"id":"railR","kind":"PowerRailRight","ports":[{"id":"in","direction":"in"}]}],"connections":[{"id":"w1","sourceNodeId":"railL","sourcePortId":"out","targetNodeId":"contact","targetPortId":"in"},{"id":"w2","sourceNodeId":"contact","sourcePortId":"out","targetNodeId":"coil","targetPortId":"in"},{"id":"w3","sourceNodeId":"coil","sourcePortId":"out","targetNodeId":"railR","targetPortId":"in"}]}]},"scenario":{"schemaVersion":"1.0","scenarioId":"start-pass","cycleMs":10,"durationMs":10,"initialValues":{"Start":true},"assertions":[{"atMs":0,"variable":"Run","operator":"Equals","expected":true}]},"variables":[{"symbol":"Start","dataType":"Bool","direction":"Input"},{"symbol":"Run","dataType":"Bool","direction":"Output"}]}
""";

    private const string AssertionFailurePayload = """
{"program":{"schemaVersion":"1.0","programId":"MAIN","networks":[{"id":"N001","nodes":[{"id":"railL","kind":"PowerRailLeft","ports":[{"id":"out","direction":"out"}]},{"id":"contact","kind":"NormallyOpenContact","variable":"Start","ports":[{"id":"in","direction":"in"},{"id":"out","direction":"out"}]},{"id":"coil","kind":"OutputCoil","variable":"Run","ports":[{"id":"in","direction":"in"},{"id":"out","direction":"out"}]},{"id":"railR","kind":"PowerRailRight","ports":[{"id":"in","direction":"in"}]}],"connections":[{"id":"w1","sourceNodeId":"railL","sourcePortId":"out","targetNodeId":"contact","targetPortId":"in"},{"id":"w2","sourceNodeId":"contact","sourcePortId":"out","targetNodeId":"coil","targetPortId":"in"},{"id":"w3","sourceNodeId":"coil","sourcePortId":"out","targetNodeId":"railR","targetPortId":"in"}]}]},"scenario":{"schemaVersion":"1.0","scenarioId":"start-fail","cycleMs":10,"durationMs":10,"initialValues":{"Start":true},"assertions":[{"atMs":10,"variable":"Run","operator":"Equals","expected":false}]},"variables":[{"symbol":"Start","dataType":"Bool","direction":"Input"},{"symbol":"Run","dataType":"Bool","direction":"Output"}]}
""";

    private const string DiagnosticFailurePayload = """
{"program":{"schemaVersion":"1.0","programId":"MAIN","networks":[{"id":"N001","nodes":[{"id":"railL","kind":"PowerRailLeft","ports":[{"id":"out","direction":"out"}]},{"id":"t1","kind":"CounterDown","variable":"DelayTimer","ports":[{"id":"in","direction":"in"},{"id":"out","direction":"out"}]},{"id":"coil","kind":"OutputCoil","variable":"Run","ports":[{"id":"in","direction":"in"},{"id":"out","direction":"out"}]},{"id":"railR","kind":"PowerRailRight","ports":[{"id":"in","direction":"in"}]}],"connections":[{"id":"w1","sourceNodeId":"railL","sourcePortId":"out","targetNodeId":"t1","targetPortId":"in"},{"id":"w2","sourceNodeId":"t1","sourcePortId":"out","targetNodeId":"coil","targetPortId":"in"},{"id":"w3","sourceNodeId":"coil","sourcePortId":"out","targetNodeId":"railR","targetPortId":"in"}]}]},"scenario":{"schemaVersion":"1.0","scenarioId":"unsupported-counter","cycleMs":10,"durationMs":10,"initialValues":{"Start":true},"assertions":[{"atMs":0,"variable":"Run","operator":"Equals","expected":true}]},"variables":[{"symbol":"Start","dataType":"Bool","direction":"Input"},{"symbol":"Run","dataType":"Bool","direction":"Output"},{"symbol":"DelayTimer","dataType":"Bool","direction":"Internal"}]}
""";

    private const string OversizedReportPayload = """
{"program":{"schemaVersion":"1.0","programId":"MAIN","networks":[{"id":"N001","nodes":[{"id":"railL","kind":"PowerRailLeft","ports":[{"id":"out","direction":"out"}]},{"id":"contact","kind":"NormallyOpenContact","variable":"Start","ports":[{"id":"in","direction":"in"},{"id":"out","direction":"out"}]},{"id":"coil","kind":"OutputCoil","variable":"Run","ports":[{"id":"in","direction":"in"},{"id":"out","direction":"out"}]},{"id":"railR","kind":"PowerRailRight","ports":[{"id":"in","direction":"in"}]}],"connections":[{"id":"w1","sourceNodeId":"railL","sourcePortId":"out","targetNodeId":"contact","targetPortId":"in"},{"id":"w2","sourceNodeId":"contact","sourcePortId":"out","targetNodeId":"coil","targetPortId":"in"},{"id":"w3","sourceNodeId":"coil","sourcePortId":"out","targetNodeId":"railR","targetPortId":"in"}]}]},"scenario":{"schemaVersion":"1.0","scenarioId":"large-trace-budget-overflow","cycleMs":1,"durationMs":19999,"initialValues":{"Start":true,"Var01":false,"Var02":true,"Var03":false,"Var04":true,"Var05":false,"Var06":true,"Var07":false,"Var08":true},"assertions":[{"atMs":0,"variable":"Run","operator":"Equals","expected":true}]},"variables":[{"symbol":"Start","dataType":"Bool","direction":"Input"},{"symbol":"Run","dataType":"Bool","direction":"Output"}]}
""";

    private static async Task<JsonElement> CallAsync(McpServer server, string tool, object arguments)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        string request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = tool, arguments }
        });
        await server.ProcessLineAsync(request, output, error);
        using var doc = JsonDocument.Parse(output.ToString());
        return doc.RootElement.GetProperty("result").Clone();
    }

    [Fact]
    public void RunTests_Descriptor_ExposesOptionalReportPersistenceAndIsNotReadOnly()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_sim_report_desc_" + Guid.NewGuid().ToString("N"));
        try
        {
            var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root));
            var descriptor = Assert.Single(router.ToolDescriptors, d => d.Name == "plc_engineering_run_tests");
            Assert.False(descriptor.ReadOnly);
            Assert.False(descriptor.Destructive);

            JsonElement schema = JsonSerializer.SerializeToElement(descriptor.InputSchema, JsonRpc.SerializerOptions);
            Assert.Equal("object", schema.GetProperty("type").GetString());
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());

            string[] required = schema.GetProperty("required").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Assert.Equal(["payload"], required);

            JsonElement reportFormat = schema.GetProperty("properties").GetProperty("reportFormat");
            Assert.Equal("string", reportFormat.GetProperty("type").GetString());
            string[] allowedFormats = reportFormat.GetProperty("enum").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Assert.Equal(["none", "json", "markdown", "html"], allowedFormats);
            Assert.Equal("boolean", schema.GetProperty("properties").GetProperty("persistReport").GetProperty("type").GetString());
            Assert.Equal("string", schema.GetProperty("properties").GetProperty("projectId").GetProperty("type").GetString());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RunTests_WithoutReportFormatOrWithNone_PreservesLegacyResponseShape()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_sim_report_none_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));

            JsonElement omitted = await CallAsync(server, "plc_engineering_run_tests", new
            {
                payload = PassingSimulationPayload
            });
            JsonElement explicitNone = await CallAsync(server, "plc_engineering_run_tests", new
            {
                payload = PassingSimulationPayload,
                reportFormat = "none"
            });

            foreach (JsonElement response in new[] { omitted, explicitNone })
            {
                Assert.False(response.GetProperty("isError").GetBoolean());
                Assert.Equal("passed", response.GetProperty("status").GetString());
                Assert.Equal("Simulated", response.GetProperty("capabilityStatus").GetString());
                Assert.Equal(1, response.GetProperty("level").GetInt32());
                Assert.True(response.GetProperty("result").GetProperty("passed").GetBoolean());
                Assert.Equal("not_run", response.GetProperty("vendorCompile").GetProperty("status").GetString());
                Assert.False(response.GetProperty("isVendorBehaviorEquivalent").GetBoolean());
                Assert.False(response.TryGetProperty("simulationReport", out _));
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("json", "application/json")]
    [InlineData("markdown", "text/markdown")]
    [InlineData("html", "text/html")]
    public async Task RunTests_WithReportFormat_ReturnsBoundedReportAndSimulationDisclaimer(
        string format,
        string expectedContentType)
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_sim_report_fmt_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            JsonElement response = await CallAsync(server, "plc_engineering_run_tests", new
            {
                payload = PassingSimulationPayload,
                reportFormat = format
            });

            Assert.False(response.GetProperty("isError").GetBoolean());
            Assert.Equal("passed", response.GetProperty("status").GetString());
            Assert.Equal("Simulated", response.GetProperty("capabilityStatus").GetString());
            Assert.False(response.GetProperty("isVendorBehaviorEquivalent").GetBoolean());

            JsonElement simResult = response.GetProperty("result");
            string traceHash = simResult.GetProperty("traceHash").GetString()!;

            JsonElement report = response.GetProperty("simulationReport");
            Assert.Equal("generated", report.GetProperty("status").GetString());
            Assert.Equal("not_requested", report.GetProperty("persistenceStatus").GetString());
            Assert.False(report.GetProperty("persisted").GetBoolean());
            Assert.Equal(JsonValueKind.Null, report.GetProperty("artifact").ValueKind);
            Assert.Equal(format, report.GetProperty("format").GetString());
            Assert.Equal(expectedContentType, report.GetProperty("contentType").GetString());
            Assert.False(report.GetProperty("truncated").GetBoolean());
            Assert.Equal(1, report.GetProperty("simulationLevel").GetInt32());
            Assert.False(report.GetProperty("isVendorCompile").GetBoolean());
            Assert.False(report.GetProperty("isVendorBehaviorEquivalent").GetBoolean());
            Assert.Equal(SimulationReportExporter.SimulationScopeDisclaimer, report.GetProperty("disclaimer").GetString());
            Assert.Equal(JsonValueKind.Null, report.GetProperty("errorCode").ValueKind);
            Assert.Equal(JsonValueKind.Null, report.GetProperty("errorMessage").ValueKind);
            Assert.Empty(report.GetProperty("diagnostics").EnumerateArray());
            Assert.Empty(response.GetProperty("diagnostics").EnumerateArray());

            string content = report.GetProperty("content").GetString()!;
            int maxOutputChars = report.GetProperty("maxOutputChars").GetInt32();
            int charCount = report.GetProperty("charCount").GetInt32();
            Assert.Equal(SimulationReportExportOptions.DefaultMaxOutputChars, maxOutputChars);
            Assert.Equal(content.Length, charCount);
            Assert.InRange(content.Length, 1, maxOutputChars);

            if (format == "json")
            {
                var doc = EngineeringJson.Deserialize<SimulationReportDocument>(content);
                Assert.NotNull(doc);
                Assert.Equal(SimulationReportExporter.ReportKind, doc!.ReportKind);
                Assert.Equal(1, doc.SimulationLevel);
                Assert.False(doc.IsVendorCompile);
                Assert.False(doc.IsVendorBehaviorEquivalent);
                Assert.Equal(SimulationReportExporter.SimulationScopeDisclaimer, doc.Disclaimer);
                Assert.True(doc.Summary.Passed);
                Assert.Equal(traceHash, doc.Summary.TraceHash);
            }
            else if (format == "markdown")
            {
                Assert.Contains("# Level 1 Simulation Report", content, StringComparison.Ordinal);
                Assert.Contains("Scope Disclaimer:", content, StringComparison.Ordinal);
                Assert.Contains("not a vendor IDE compilation", content, StringComparison.Ordinal);
                Assert.Contains("PASSED", content, StringComparison.Ordinal);
                Assert.Contains(traceHash, content, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("<!DOCTYPE html>", content, StringComparison.Ordinal);
                Assert.Contains("Scope Disclaimer:", content, StringComparison.Ordinal);
                Assert.Contains("not a vendor IDE compilation", content, StringComparison.Ordinal);
                Assert.Contains("PASSED", content, StringComparison.Ordinal);
                Assert.Contains(traceHash, content, StringComparison.Ordinal);
                Assert.DoesNotContain("<script", content, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RunTests_PersistReport_RequiresExistingProjectAndGetArtifactsReturnsContentAddressedReport()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_sim_report_persist_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));

            JsonElement missingProject = await CallAsync(server, "plc_engineering_run_tests", new
            {
                payload = PassingSimulationPayload,
                reportFormat = "json",
                persistReport = true,
                projectId = "report-project"
            });
            Assert.Equal("invalid", missingProject.GetProperty("status").GetString());
            Assert.Equal("E_PROJECT_NOT_FOUND", Assert.Single(missingProject.GetProperty("diagnostics").EnumerateArray()).GetProperty("code").GetString());
            Assert.False(Directory.Exists(Path.Combine(root, "engineering-projects", "projects")));

            JsonElement createdProject = await CallAsync(server, "plc_engineering_create_project", new
            {
                payload = "{\"schemaVersion\":\"1.0\",\"projectId\":\"report-project\",\"name\":\"Report Project\"}"
            });
            Assert.Equal("draft", createdProject.GetProperty("status").GetString());
            Assert.True(createdProject.GetProperty("workspacePersisted").GetBoolean());

            object request = new
            {
                payload = PassingSimulationPayload,
                reportFormat = "json",
                persistReport = true,
                projectId = "report-project"
            };
            JsonElement first = await CallAsync(server, "plc_engineering_run_tests", request);
            JsonElement second = await CallAsync(server, "plc_engineering_run_tests", request);

            foreach (JsonElement response in new[] { first, second })
            {
                Assert.Equal("passed", response.GetProperty("status").GetString());
                JsonElement report = response.GetProperty("simulationReport");
                Assert.Equal("persisted", report.GetProperty("persistenceStatus").GetString());
                Assert.True(report.GetProperty("persisted").GetBoolean());
                Assert.Empty(report.GetProperty("diagnostics").EnumerateArray());
                JsonElement artifact = report.GetProperty("artifact");
                Assert.Equal("simulation-report-json", artifact.GetProperty("kind").GetString());
                Assert.True(artifact.GetProperty("persisted").GetBoolean());
                Assert.Equal(64, artifact.GetProperty("sha256").GetString()!.Length);
            }

            string firstArtifactId = first.GetProperty("simulationReport").GetProperty("artifact").GetProperty("artifactId").GetString()!;
            string secondArtifactId = second.GetProperty("simulationReport").GetProperty("artifact").GetProperty("artifactId").GetString()!;
            Assert.Equal(firstArtifactId, secondArtifactId);

            JsonElement listed = await CallAsync(server, "plc_engineering_get_artifacts", new { projectId = "report-project" });
            Assert.Equal("available", listed.GetProperty("status").GetString());
            JsonElement[] artifacts = listed.GetProperty("artifacts").EnumerateArray().ToArray();
            Assert.Equal(2, artifacts.Length);
            JsonElement listedReport = Assert.Single(artifacts, artifact => artifact.GetProperty("kind").GetString() == "simulation-report-json");
            Assert.Equal(firstArtifactId, listedReport.GetProperty("artifactId").GetString());
            string relativePath = listedReport.GetProperty("relativePath").GetString()!;
            Assert.True(File.Exists(Path.Combine(root, "engineering-projects", relativePath.Replace('/', Path.DirectorySeparatorChar))));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RunTests_PersistResult_RequiresExistingProjectAndGetArtifactsReturnsContentAddressedResult()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_sim_result_persist_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));

            JsonElement missingProject = await CallAsync(server, "plc_engineering_run_tests", new
            {
                payload = PassingSimulationPayload,
                persistResult = true,
                projectId = "result-project"
            });
            Assert.Equal("invalid", missingProject.GetProperty("status").GetString());
            Assert.Equal("E_PROJECT_NOT_FOUND", Assert.Single(missingProject.GetProperty("diagnostics").EnumerateArray()).GetProperty("code").GetString());

            JsonElement createdProject = await CallAsync(server, "plc_engineering_create_project", new
            {
                payload = "{\"schemaVersion\":\"1.0\",\"projectId\":\"result-project\",\"name\":\"Result Project\"}"
            });
            Assert.Equal("draft", createdProject.GetProperty("status").GetString());

            object request = new
            {
                payload = PassingSimulationPayload,
                persistResult = true,
                projectId = "result-project"
            };
            JsonElement first = await CallAsync(server, "plc_engineering_run_tests", request);
            JsonElement second = await CallAsync(server, "plc_engineering_run_tests", request);

            foreach (JsonElement response in new[] { first, second })
            {
                Assert.Equal("passed", response.GetProperty("status").GetString());
                JsonElement persistence = response.GetProperty("simulationResultPersistence");
                Assert.Equal("persisted", persistence.GetProperty("status").GetString());
                Assert.True(persistence.GetProperty("persisted").GetBoolean());
                JsonElement artifact = persistence.GetProperty("artifact");
                Assert.Equal("simulation-result-json", artifact.GetProperty("kind").GetString());
                Assert.True(artifact.GetProperty("persisted").GetBoolean());
                Assert.Equal(64, artifact.GetProperty("sha256").GetString()!.Length);
            }

            string firstArtifactId = first.GetProperty("simulationResultPersistence").GetProperty("artifact").GetProperty("artifactId").GetString()!;
            string secondArtifactId = second.GetProperty("simulationResultPersistence").GetProperty("artifact").GetProperty("artifactId").GetString()!;
            Assert.Equal(firstArtifactId, secondArtifactId);

            JsonElement listed = await CallAsync(server, "plc_engineering_get_artifacts", new { projectId = "result-project" });
            Assert.Equal("available", listed.GetProperty("status").GetString());
            JsonElement[] artifacts = listed.GetProperty("artifacts").EnumerateArray().ToArray();
            Assert.Equal(2, artifacts.Length);
            JsonElement listedResult = Assert.Single(artifacts, artifact => artifact.GetProperty("kind").GetString() == "simulation-result-json");
            Assert.Equal(firstArtifactId, listedResult.GetProperty("artifactId").GetString());
            string relativePath = listedResult.GetProperty("relativePath").GetString()!;
            string persistedPath = Path.Combine(root, "engineering-projects", relativePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(persistedPath));
            using JsonDocument persisted = JsonDocument.Parse(await File.ReadAllTextAsync(persistedPath));
            Assert.True(persisted.RootElement.GetProperty("passed").GetBoolean());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RunTests_PersistReport_RequiresFormatAndExplicitPersistenceFlag()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_sim_report_persist_args_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            JsonElement missingFormat = await CallAsync(server, "plc_engineering_run_tests", new
            {
                payload = PassingSimulationPayload,
                persistReport = true,
                projectId = "report-project"
            });
            Assert.Equal("E_REPORT_FORMAT_REQUIRED", Assert.Single(missingFormat.GetProperty("diagnostics").EnumerateArray()).GetProperty("code").GetString());

            JsonElement missingFlag = await CallAsync(server, "plc_engineering_run_tests", new
            {
                payload = PassingSimulationPayload,
                reportFormat = "json",
                projectId = "report-project"
            });
            Assert.Equal("E_REPORT_PERSISTENCE_REQUIRED", Assert.Single(missingFlag.GetProperty("diagnostics").EnumerateArray()).GetProperty("code").GetString());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("json")]
    [InlineData("markdown")]
    [InlineData("html")]
    public async Task RunTests_FailedSimulationAndDiagnostics_ArePreservedInReports(string format)
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_sim_report_fail_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));

            JsonElement assertionFail = await CallAsync(server, "plc_engineering_run_tests", new
            {
                payload = AssertionFailurePayload,
                reportFormat = format
            });
            Assert.False(assertionFail.GetProperty("isError").GetBoolean());
            Assert.Equal("failed", assertionFail.GetProperty("status").GetString());
            Assert.False(assertionFail.GetProperty("result").GetProperty("passed").GetBoolean());
            JsonElement assertionReport = assertionFail.GetProperty("simulationReport");
            Assert.Equal("generated", assertionReport.GetProperty("status").GetString());
            string assertionContent = assertionReport.GetProperty("content").GetString()!;
            Assert.Contains("not a vendor IDE compilation", assertionContent, StringComparison.Ordinal);
            Assert.Contains("start-fail", assertionContent, StringComparison.Ordinal);
            Assert.Contains("Run", assertionContent, StringComparison.Ordinal);

            JsonElement diagFail = await CallAsync(server, "plc_engineering_run_tests", new
            {
                payload = DiagnosticFailurePayload,
                reportFormat = format
            });
            Assert.False(diagFail.GetProperty("isError").GetBoolean());
            Assert.Equal("failed", diagFail.GetProperty("status").GetString());
            Assert.False(diagFail.GetProperty("result").GetProperty("passed").GetBoolean());
            Assert.Contains(diagFail.GetProperty("result").GetProperty("diagnostics").EnumerateArray(),
                d => d.GetProperty("code").GetString() == "E_SIM_UNSUPPORTED_NODE");

            JsonElement diagReport = diagFail.GetProperty("simulationReport");
            Assert.Equal("generated", diagReport.GetProperty("status").GetString());
            string diagContent = diagReport.GetProperty("content").GetString()!;
            Assert.Contains("not a vendor IDE compilation", diagContent, StringComparison.Ordinal);
            Assert.Contains("E_SIM_UNSUPPORTED_NODE", diagContent, StringComparison.Ordinal);
            Assert.Contains("CounterDown", diagContent, StringComparison.Ordinal);

            if (format == "json")
            {
                var doc = EngineeringJson.Deserialize<SimulationReportDocument>(diagContent)!;
                Assert.False(doc.Summary.Passed);
                Assert.True(doc.Summary.DiagnosticErrors >= 1);
                Assert.Contains(doc.Result.Diagnostics, d => d.Code == "E_SIM_UNSUPPORTED_NODE");
            }
            else
            {
                Assert.Contains("FAILED", diagContent, StringComparison.Ordinal);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RunTests_UnsupportedOrNonStringReportFormat_IsRejectedExplicitly()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_sim_report_badfmt_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));

            foreach (string badFormat in new[] { "pdf", "xml", "", "JSON" })
            {
                JsonElement rejected = await CallAsync(server, "plc_engineering_run_tests", new
                {
                    payload = PassingSimulationPayload,
                    reportFormat = badFormat
                });

                Assert.False(rejected.GetProperty("isError").GetBoolean());
                Assert.Equal("invalid", rejected.GetProperty("status").GetString());
                Assert.Equal("Unsupported", rejected.GetProperty("capabilityStatus").GetString());
                Assert.False(rejected.TryGetProperty("simulationReport", out _));
                JsonElement diagnostic = Assert.Single(rejected.GetProperty("diagnostics").EnumerateArray());
                Assert.Equal("E_REPORT_FORMAT_UNSUPPORTED", diagnostic.GetProperty("code").GetString());
                Assert.Equal("reportFormat", diagnostic.GetProperty("path").GetString());
                Assert.Equal("Error", diagnostic.GetProperty("severity").GetString());
            }

            JsonElement nonString = await CallAsync(server, "plc_engineering_run_tests", new
            {
                payload = PassingSimulationPayload,
                reportFormat = 123
            });
            Assert.False(nonString.GetProperty("isError").GetBoolean());
            Assert.Equal("invalid", nonString.GetProperty("status").GetString());
            Assert.False(nonString.TryGetProperty("simulationReport", out _));
            JsonElement typeDiag = Assert.Single(nonString.GetProperty("diagnostics").EnumerateArray());
            Assert.Equal("E_REPORT_FORMAT_TYPE", typeDiag.GetProperty("code").GetString());
            Assert.Equal("reportFormat", typeDiag.GetProperty("path").GetString());
            Assert.Equal("Error", typeDiag.GetProperty("severity").GetString());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("json")]
    [InlineData("markdown")]
    [InlineData("html")]
    public async Task RunTests_ReportOutputBudgetExceeded_ReturnsExplicitDiagnosticWithoutSilentTruncation(string format)
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_sim_report_budget_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            JsonElement response = await CallAsync(server, "plc_engineering_run_tests", new
            {
                payload = OversizedReportPayload,
                reportFormat = format
            });

            Assert.False(response.GetProperty("isError").GetBoolean());
            Assert.Equal("passed", response.GetProperty("status").GetString());

            JsonElement report = response.GetProperty("simulationReport");
            Assert.Equal("not_generated", report.GetProperty("status").GetString());
            Assert.Equal(format, report.GetProperty("format").GetString());
            Assert.Equal(JsonValueKind.Null, report.GetProperty("content").ValueKind);
            Assert.False(report.GetProperty("truncated").GetBoolean());
            Assert.Equal(SimulationReportExporter.ErrorCodeOutputBudget, report.GetProperty("errorCode").GetString());
            Assert.Contains("without truncation", report.GetProperty("errorMessage").GetString(), StringComparison.OrdinalIgnoreCase);

            int maxOutputChars = report.GetProperty("maxOutputChars").GetInt32();
            int actualChars = report.GetProperty("charCount").GetInt32();
            Assert.Equal(SimulationReportExportOptions.DefaultMaxOutputChars, maxOutputChars);
            Assert.True(actualChars > maxOutputChars);

            JsonElement reportDiag = Assert.Single(report.GetProperty("diagnostics").EnumerateArray());
            Assert.Equal(SimulationReportExporter.ErrorCodeOutputBudget, reportDiag.GetProperty("code").GetString());
            Assert.Equal("simulationReport", reportDiag.GetProperty("path").GetString());
            Assert.Equal("Error", reportDiag.GetProperty("severity").GetString());
            Assert.Contains("without truncation", reportDiag.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);

            JsonElement topDiag = Assert.Single(response.GetProperty("diagnostics").EnumerateArray());
            Assert.Equal(SimulationReportExporter.ErrorCodeOutputBudget, topDiag.GetProperty("code").GetString());
            Assert.Equal("Error", topDiag.GetProperty("severity").GetString());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
