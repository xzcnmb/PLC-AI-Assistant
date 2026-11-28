using System.Text.Json;
using PlcMcp.Adapters;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

public sealed class EngineeringMcpTests
{
    [Theory]
    [InlineData("plc_engineering_validate")]
    [InlineData("plc_engineering_render_ladder")]
    public async Task EngineeringValidation_RejectsMissingNodeKindDespiteModelDefault(string tool)
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_schema_default_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            var result = await CallAsync(server, tool, new
            {
                schema = "ladder",
                payload = """{"schemaVersion":"1.0","programId":"MAIN","networks":[{"id":"N1","nodes":[{"id":"n1"}]}]}"""
            });
            Assert.False(result.GetProperty("isError").GetBoolean());
            Assert.False(result.GetProperty("irValidated").GetBoolean());
            Assert.Contains(result.GetProperty("diagnostics").EnumerateArray(), diagnostic =>
                diagnostic.GetProperty("code").GetString() == "E_SCHEMA_REQUIRED"
                && diagnostic.GetProperty("path").GetString() == "/networks/0/nodes/0");
            Assert.Equal("not_run", result.GetProperty("vendorCompile").GetProperty("status").GetString());
            if (tool == "plc_engineering_render_ladder")
                Assert.Equal(JsonValueKind.Null, result.GetProperty("svgPreview").GetProperty("svg").ValueKind);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private static async Task<JsonElement> CallAsync(McpServer server, string tool, object arguments)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } });
        await server.ProcessLineAsync(request, output, error);
        using var doc = JsonDocument.Parse(output.ToString());
        return doc.RootElement.GetProperty("result").Clone();
    }

    [Fact]
    public async Task DoctorAndCapabilityReport_AreReadOnlyAndDoNotClaimVendorCompiler()
    {
        var root = Path.Combine(Path.GetTempPath(), "plcmcp_mcp_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            var doctor = await CallAsync(server, "plc_doctor", new { });
            Assert.False(doctor.GetProperty("isError").GetBoolean());
            var report = await CallAsync(server, "plc_get_capabilities_report", new { targetId = "sim-siemens" });
            Assert.False(report.GetProperty("isError").GetBoolean());
            Assert.Equal("capability-report-v1", report.GetProperty("schemaVersion").GetString());
            Assert.Equal("sim-siemens", report.GetProperty("targetId").GetString());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LintProgram_StatesThatItIsNotVendorCompilation()
    {
        var root = Path.Combine(Path.GetTempPath(), "plcmcp_mcp_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            var lint = await CallAsync(server, "plc_lint_program", new { source = "PROGRAM X\nVAR x : BOOL; END_VAR\nIF x THEN x := FALSE; END_IF;\nEND_PROGRAM" });
            Assert.False(lint.GetProperty("isError").GetBoolean());
            Assert.False(lint.GetProperty("isVendorCompiler").GetBoolean());
            var unsupported = await CallAsync(server, "plc_compile_project", new { targetId = "sim-siemens" });
            Assert.True(unsupported.GetProperty("isError").GetBoolean());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task AuditQuery_VerifiesEmptyLedger()
    {
        var root = Path.Combine(Path.GetTempPath(), "plcmcp_mcp_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            var audit = await CallAsync(server, "plc_get_audit", new { });
            Assert.True(audit.GetProperty("verification").GetProperty("isValid").GetBoolean());
            Assert.Equal(0, audit.GetProperty("records").GetArrayLength());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task EngineeringValidation_UsesInlineJsonAndReturnsStructuredDiagnostics()
    {
        var root = Path.Combine(Path.GetTempPath(), "plcmcp_mcp_" + Guid.NewGuid().ToString("N"));
        try
        {
            var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root));
            var descriptor = Assert.Single(router.ToolDescriptors, x => x.Name == "plc_engineering_validate");
            Assert.True(descriptor.ReadOnly);
            Assert.False(descriptor.Destructive);

            var server = new McpServer(router);
            var project = await CallAsync(server, "plc_engineering_validate", new
            {
                schema = "project",
                payload = """{"schemaVersion":"1.0","projectId":"demo","name":"Demo","variables":[]}"""
            });
            Assert.False(project.GetProperty("isError").GetBoolean());
            Assert.True(project.GetProperty("irValidated").GetBoolean());
            Assert.Empty(project.GetProperty("diagnostics").EnumerateArray());
            Assert.Equal("not_requested", project.GetProperty("svgPreview").GetProperty("status").GetString());
            Assert.Equal("not_run", project.GetProperty("vendorCompile").GetProperty("status").GetString());

            var ladder = await CallAsync(server, "plc_engineering_validate", new
            {
                schema = "ladder",
                payload = """{"schemaVersion":"1.0","programId":"demo","networks":[]}"""
            });
            Assert.False(ladder.GetProperty("isError").GetBoolean());
            Assert.True(ladder.GetProperty("irValidated").GetBoolean());
            Assert.Empty(ladder.GetProperty("diagnostics").EnumerateArray());
            Assert.Equal("not_run", ladder.GetProperty("vendorCompile").GetProperty("status").GetString());

            var invalidProject = await CallAsync(server, "plc_engineering_validate", new
            {
                schema = "project",
                payload = """{"schemaVersion":"1.0","projectId":"","name":""}"""
            });
            Assert.False(invalidProject.GetProperty("isError").GetBoolean());
            Assert.False(invalidProject.GetProperty("irValidated").GetBoolean());
            Assert.Contains(invalidProject.GetProperty("diagnostics").EnumerateArray(),
                d => d.GetProperty("code").GetString() == "E_REQUIRED");
            Assert.Equal("not_run", invalidProject.GetProperty("vendorCompile").GetProperty("status").GetString());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LadderPreview_ValidatesIrAndReturnsPreviewOnlySvg()
    {
        var root = Path.Combine(Path.GetTempPath(), "plcmcp_mcp_" + Guid.NewGuid().ToString("N"));
        try
        {
            var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root));
            var descriptor = Assert.Single(router.ToolDescriptors, x => x.Name == "plc_engineering_render_ladder");
            Assert.False(descriptor.ReadOnly);
            Assert.False(descriptor.Destructive);

            var server = new McpServer(router);
            var preview = await CallAsync(server, "plc_engineering_render_ladder", new
            {
                schema = "ladder",
                payload = """{"schemaVersion":"1.0","programId":"demo","networks":[{"id":"main","nodes":[{"id":"contact","kind":"NormallyOpenContact","variable":"Ready"},{"id":"coil","kind":"OutputCoil","variable":"Run"}],"connections":[{"id":"c1","sourceNodeId":"contact","sourcePortId":"out","targetNodeId":"coil","targetPortId":"in"}]}]}"""
            });

            Assert.False(preview.GetProperty("isError").GetBoolean());
            Assert.True(preview.GetProperty("irValidated").GetBoolean());
            var svg = preview.GetProperty("svgPreview");
            Assert.Equal("generated", svg.GetProperty("status").GetString());
            Assert.True(svg.GetProperty("isPreview").GetBoolean());
            Assert.Contains("<svg", svg.GetProperty("svg").GetString());
            Assert.Equal("not_run", preview.GetProperty("vendorCompile").GetProperty("status").GetString());

            var invalid = await CallAsync(server, "plc_engineering_render_ladder", new
            {
                schema = "ladder",
                payload = """{"schemaVersion":"1.0","programId":"demo","networks":[{"id":"main","nodes":[{"id":"contact","kind":"NormallyOpenContact"}],"connections":[]}] }"""
            });
            Assert.False(invalid.GetProperty("isError").GetBoolean());
            Assert.False(invalid.GetProperty("irValidated").GetBoolean());
            var invalidSvg = invalid.GetProperty("svgPreview");
            Assert.Equal("not_generated", invalidSvg.GetProperty("status").GetString());
            Assert.Equal("image/svg+xml", invalidSvg.GetProperty("contentType").GetString());
            Assert.True(invalidSvg.GetProperty("isPreview").GetBoolean());
            Assert.Equal(JsonValueKind.Null, invalidSvg.GetProperty("svg").ValueKind);
            Assert.Empty(invalidSvg.GetProperty("diagnostics").EnumerateArray());
            Assert.Contains(invalid.GetProperty("diagnostics").EnumerateArray(),
                d => d.GetProperty("code").GetString() == "E_VARIABLE_REQUIRED");
            Assert.Equal("not_run", invalid.GetProperty("vendorCompile").GetProperty("status").GetString());

            var invalidJson = await CallAsync(server, "plc_engineering_render_ladder", new { schema = "ladder", payload = "{broken" });
            var invalidJsonSvg = invalidJson.GetProperty("svgPreview");
            Assert.Equal("not_generated", invalidJsonSvg.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, invalidJsonSvg.GetProperty("svg").ValueKind);
            Assert.Contains(invalidJson.GetProperty("diagnostics").EnumerateArray(),
                d => d.GetProperty("code").GetString() == "E_JSON_INVALID");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task EngineeringTools_RejectOversizedInvalidAndUnknownSchemas()
    {
        var root = Path.Combine(Path.GetTempPath(), "plcmcp_mcp_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            var oversized = await CallAsync(server, "plc_engineering_validate", new
            {
                schema = "project",
                payload = new string(' ', 65_537)
            });
            Assert.False(oversized.GetProperty("isError").GetBoolean());
            Assert.Contains(oversized.GetProperty("diagnostics").EnumerateArray(),
                d => d.GetProperty("code").GetString() == "E_PAYLOAD_SIZE");

            var invalidJson = await CallAsync(server, "plc_engineering_validate", new { schema = "project", payload = "{broken" });
            Assert.False(invalidJson.GetProperty("isError").GetBoolean());
            Assert.Contains(invalidJson.GetProperty("diagnostics").EnumerateArray(),
                d => d.GetProperty("code").GetString() == "E_JSON_INVALID");

            var unknownSchema = await CallAsync(server, "plc_engineering_validate", new { schema = "robot", payload = "{}" });
            Assert.False(unknownSchema.GetProperty("isError").GetBoolean());
            Assert.Contains(unknownSchema.GetProperty("diagnostics").EnumerateArray(),
                d => d.GetProperty("code").GetString() == "E_SCHEMA_UNSUPPORTED");

            var unknownVersion = await CallAsync(server, "plc_engineering_validate", new
            {
                schema = "ladder",
                payload = """{"schemaVersion":"99.0","programId":"demo","networks":[]}"""
            });
            Assert.False(unknownVersion.GetProperty("isError").GetBoolean());
            Assert.Contains(unknownVersion.GetProperty("diagnostics").EnumerateArray(),
                d => d.GetProperty("code").GetString() == "E_SCHEMA_VERSION");

            var unknownField = await CallAsync(server, "plc_engineering_validate", new
            {
                schema = "project",
                payload = """{"schemaVersion":"1.0","projectId":"demo","name":"Demo","variables":[],"unexpected":true}"""
            });
            Assert.False(unknownField.GetProperty("isError").GetBoolean());
            var unknownFieldDiagnostic = Assert.Single(unknownField.GetProperty("diagnostics").EnumerateArray());
            Assert.Equal("E_SCHEMA_INVALID", unknownFieldDiagnostic.GetProperty("code").GetString());
            Assert.Contains("unknown field", unknownFieldDiagnostic.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("$.unexpected", unknownFieldDiagnostic.GetProperty("path").GetString());

            var illegalStructure = await CallAsync(server, "plc_engineering_validate", new
            {
                schema = "ladder",
                payload = """{"schemaVersion":"1.0","programId":"demo","networks":[null]}"""
            });
            Assert.False(illegalStructure.GetProperty("isError").GetBoolean());
            Assert.Contains(illegalStructure.GetProperty("diagnostics").EnumerateArray(),
                d => d.GetProperty("code").GetString() == "E_NULL_ENTRY");

            string tooDeep = "{\"schemaVersion\":\"1.0\",\"programId\":\"demo\",\"networks\":" +
                new string('[', 33) + "{}" + new string(']', 33) + "}";
            var depthExceeded = await CallAsync(server, "plc_engineering_validate", new { schema = "ladder", payload = tooDeep });
            Assert.False(depthExceeded.GetProperty("isError").GetBoolean());
            Assert.Contains(depthExceeded.GetProperty("diagnostics").EnumerateArray(),
                d => d.GetProperty("code").GetString() == "E_JSON_DEPTH");

            var unknownArgument = await CallAsync(server, "plc_engineering_validate", new
            {
                schema = "project",
                payload = "{}",
                unexpected = true
            });
            Assert.True(unknownArgument.GetProperty("isError").GetBoolean());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task LadderPreview_CanPersistAndListPreviewArtifactForExistingProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "plcmcp_mcp_preview_" + Guid.NewGuid().ToString("N"));
        try
        {
            var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root));
            var descriptor = Assert.Single(router.ToolDescriptors, x => x.Name == "plc_engineering_render_ladder");
            Assert.False(descriptor.ReadOnly);
            Assert.False(descriptor.Destructive);

            var server = new McpServer(router);
            JsonElement created = await CallAsync(server, "plc_engineering_create_project", new
            {
                payload = "{\"schemaVersion\":\"1.0\",\"projectId\":\"preview-project\",\"name\":\"Preview Project\"}"
            });
            Assert.Equal("draft", created.GetProperty("status").GetString());

            const string ladderPayload = """{"schemaVersion":"1.0","programId":"demo","networks":[{"id":"main","nodes":[{"id":"contact","kind":"NormallyOpenContact","variable":"Ready"},{"id":"coil","kind":"OutputCoil","variable":"Run"}],"connections":[{"id":"c1","sourceNodeId":"contact","sourcePortId":"out","targetNodeId":"coil","targetPortId":"in"}]}]}""";
            JsonElement persisted = await CallAsync(server, "plc_engineering_render_ladder", new
            {
                schema = "ladder",
                payload = ladderPayload,
                persistPreview = true,
                projectId = "preview-project"
            });

            Assert.False(persisted.GetProperty("isError").GetBoolean());
            JsonElement preview = persisted.GetProperty("svgPreview");
            Assert.Equal("generated", preview.GetProperty("status").GetString());
            Assert.Equal("persisted", preview.GetProperty("persistenceStatus").GetString());
            Assert.True(preview.GetProperty("persisted").GetBoolean());
            JsonElement artifact = preview.GetProperty("artifact");
            Assert.Equal("simulation-preview-svg", artifact.GetProperty("kind").GetString());
            Assert.Equal(64, artifact.GetProperty("sha256").GetString()!.Length);

            JsonElement artifacts = await CallAsync(server, "plc_engineering_get_artifacts", new { projectId = "preview-project" });
            Assert.Equal(2, artifacts.GetProperty("artifacts").GetArrayLength());
            Assert.Contains(artifacts.GetProperty("artifacts").EnumerateArray(), item =>
                item.GetProperty("kind").GetString() == "simulation-preview-svg" &&
                item.GetProperty("sha256").GetString() == artifact.GetProperty("sha256").GetString());

            JsonElement missingProject = await CallAsync(server, "plc_engineering_render_ladder", new
            {
                schema = "ladder",
                payload = ladderPayload,
                persistPreview = true,
                projectId = "missing-preview-project"
            });
            Assert.Equal("generated", missingProject.GetProperty("svgPreview").GetProperty("status").GetString());
            Assert.Equal("failed", missingProject.GetProperty("svgPreview").GetProperty("persistenceStatus").GetString());
            Assert.Contains(missingProject.GetProperty("svgPreview").GetProperty("diagnostics").EnumerateArray(), item =>
                item.GetProperty("code").GetString() == "E_PROJECT_NOT_FOUND");

            JsonElement missingId = await CallAsync(server, "plc_engineering_render_ladder", new
            {
                schema = "ladder",
                payload = ladderPayload,
                persistPreview = true
            });
            Assert.True(missingId.GetProperty("isError").GetBoolean());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task EngineeringWorkflowTools_RunPlanningGenerationAndLevel1Simulation()
    {
        var root = Path.Combine(Path.GetTempPath(), "plcmcp_workflow_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root + "_descriptors"));
            foreach (string name in new[]
            {
                "plc_engineering_create_project", "plc_engineering_capabilities", "plc_engineering_analyze_requirements", "plc_engineering_get_questions",
                "plc_engineering_generate_io", "plc_engineering_generate_logic", "plc_engineering_generate_ladder",
                "plc_engineering_generate_st", "plc_engineering_run_tests", "plc_engineering_compare",
                "plc_engineering_get_artifacts", "plc_engineering_build", "plc_engineering_export", "plc_engineering_get_job"
            })
                Assert.Contains(router.ToolDescriptors, descriptor => descriptor.Name == name);

            var plan = await CallAsync(server, "plc_engineering_generate_logic", new
            {
                payload = """{"projectId":"demo","projectName":"Demo Conveyor","requirements":[{"id":"REQ-1","title":"Run","description":"Run conveyor","sourceText":"Run conveyor","category":"Sequence","expectedBehavior":"Run"}],"conveyorMotorTemplates":[{"deviceId":"motor","deviceName":"Motor","symbolPrefix":"Motor","startFeedbackTimeoutMs":2000,"powerLossPolicy":"SafeStopRequireManualRestart","requirementTraces":{"defaultRequirementIds":["REQ-1"]}}]}"""
            });
            Assert.False(plan.GetProperty("isError").GetBoolean());
            Assert.Equal("draft", plan.GetProperty("status").GetString());
            Assert.False(plan.GetProperty("nativeVendorArtifactGenerated").GetBoolean());
            Assert.Equal("not_run", plan.GetProperty("vendorCompile").GetProperty("status").GetString());

            const string generationPayload = """
{"project":{"schemaVersion":"1.0","projectId":"demo","name":"Demo","requirements":[{"id":"REQ-1","title":"Run","description":"Run","sourceText":"Run","category":"Sequence","expectedBehavior":"Run"}],"variables":[{"symbol":"Start","dataType":"Bool","direction":"Input"},{"symbol":"Run","dataType":"Bool","direction":"Output"}]},"request":{"programId":"MAIN","rungs":[{"id":"r1","title":"Run","condition":"Start","outputVariable":"Run","outputKind":"OutputCoil","sourceRequirementIds":["REQ-1"]}]}}
""";
            var ladder = await CallAsync(server, "plc_engineering_generate_ladder", new { payload = generationPayload });
            Assert.False(ladder.GetProperty("isError").GetBoolean());
            Assert.Equal("generated", ladder.GetProperty("status").GetString());
            Assert.False(ladder.GetProperty("isVendorNativeArtifact").GetBoolean());
            var generated = ladder.GetProperty("ladder");
            Assert.Equal("MAIN", generated.GetProperty("programId").GetString());

            var simulation = await CallAsync(server, "plc_engineering_run_tests", new
            {
                payload = """
{"program":{"schemaVersion":"1.0","programId":"MAIN","networks":[{"id":"N001","nodes":[{"id":"railL","kind":"PowerRailLeft","ports":[{"id":"out","direction":"out"}]},{"id":"contact","kind":"NormallyOpenContact","variable":"Start","ports":[{"id":"in","direction":"in"},{"id":"out","direction":"out"}]},{"id":"coil","kind":"OutputCoil","variable":"Run","ports":[{"id":"in","direction":"in"},{"id":"out","direction":"out"}]},{"id":"railR","kind":"PowerRailRight","ports":[{"id":"in","direction":"in"}]}],"connections":[{"id":"w1","sourceNodeId":"railL","sourcePortId":"out","targetNodeId":"contact","targetPortId":"in"},{"id":"w2","sourceNodeId":"contact","sourcePortId":"out","targetNodeId":"coil","targetPortId":"in"},{"id":"w3","sourceNodeId":"coil","sourcePortId":"out","targetNodeId":"railR","targetPortId":"in"}]}]},"scenario":{"schemaVersion":"1.0","scenarioId":"start","cycleMs":10,"durationMs":10,"initialValues":{"Start":true},"assertions":[{"atMs":0,"variable":"Run","operator":"Equals","expected":true}]},"variables":[{"symbol":"Start","dataType":"Bool","direction":"Input"},{"symbol":"Run","dataType":"Bool","direction":"Output"}]}
"""
            });
            Assert.False(simulation.GetProperty("isError").GetBoolean());
            Assert.Equal("passed", simulation.GetProperty("status").GetString());
            Assert.Equal("Simulated", simulation.GetProperty("capabilityStatus").GetString());
            Assert.True(simulation.GetProperty("result").GetProperty("passed").GetBoolean());

            var build = await CallAsync(server, "plc_engineering_build", new { payload = "{}" });
            Assert.False(build.GetProperty("isError").GetBoolean());
            Assert.Equal("unsupported", build.GetProperty("status").GetString());
            Assert.Equal("Unsupported", build.GetProperty("capabilityStatus").GetString());
        }
        finally
        {
            foreach (string path in new[] { root, root + "_descriptors" })
                if (Directory.Exists(path)) Directory.Delete(path, true);
        }
    }

    [Fact]
    public async Task EngineeringGeneration_PersistsOnlyWhenRequestedAndRequiresExactStoredProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "plcmcp_generation_artifacts_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            const string projectJson = """{"schemaVersion":"1.0","projectId":"persist-gen","name":"Persist Generation","requirements":[{"id":"REQ-1","title":"Run","description":"Run","sourceText":"Run","category":"Sequence","expectedBehavior":"Run"}],"variables":[{"symbol":"Start","dataType":"Bool","direction":"Input"},{"symbol":"Run","dataType":"Bool","direction":"Output"}]}""";
            const string generationPayload = """
{"project":{"schemaVersion":"1.0","projectId":"persist-gen","name":"Persist Generation","requirements":[{"id":"REQ-1","title":"Run","description":"Run","sourceText":"Run","category":"Sequence","expectedBehavior":"Run"}],"variables":[{"symbol":"Start","dataType":"Bool","direction":"Input"},{"symbol":"Run","dataType":"Bool","direction":"Output"}]},"request":{"programId":"MAIN","rungs":[{"id":"r1","title":"Run","condition":"Start","outputVariable":"Run","outputKind":"OutputCoil","sourceRequirementIds":["REQ-1"]}]}}
""";

            JsonElement withoutPersist = await CallAsync(server, "plc_engineering_generate_ladder", new { payload = generationPayload });
            Assert.Equal("generated", withoutPersist.GetProperty("status").GetString());
            Assert.False(withoutPersist.GetProperty("persisted").GetBoolean());

            JsonElement created = await CallAsync(server, "plc_engineering_create_project", new { payload = projectJson });
            Assert.Equal("draft", created.GetProperty("status").GetString());

            JsonElement ladder = await CallAsync(server, "plc_engineering_generate_ladder", new
            {
                payload = generationPayload,
                persistArtifact = true
            });
            Assert.Equal("generated", ladder.GetProperty("status").GetString());
            Assert.True(ladder.GetProperty("persisted").GetBoolean());
            Assert.Equal("ladder-ir-json", ladder.GetProperty("artifact").GetProperty("kind").GetString());

            JsonElement structuredText = await CallAsync(server, "plc_engineering_generate_st", new
            {
                payload = generationPayload,
                persistArtifact = true
            });
            Assert.Equal("generated", structuredText.GetProperty("status").GetString());
            Assert.True(structuredText.GetProperty("persisted").GetBoolean());
            Assert.Equal("structured-text", structuredText.GetProperty("artifact").GetProperty("kind").GetString());

            JsonElement artifacts = await CallAsync(server, "plc_engineering_get_artifacts", new { projectId = "persist-gen" });
            Assert.Equal(3, artifacts.GetProperty("artifacts").GetArrayLength());
            Assert.Contains(artifacts.GetProperty("artifacts").EnumerateArray(), item => item.GetProperty("kind").GetString() == "ladder-ir-json");
            Assert.Contains(artifacts.GetProperty("artifacts").EnumerateArray(), item => item.GetProperty("kind").GetString() == "structured-text");

            const string changedProjectPayload = """
{"project":{"schemaVersion":"1.0","projectId":"persist-gen","name":"Altered Project","requirements":[{"id":"REQ-1","title":"Run","description":"Run","sourceText":"Run","category":"Sequence","expectedBehavior":"Run"}],"variables":[{"symbol":"Start","dataType":"Bool","direction":"Input"},{"symbol":"Run","dataType":"Bool","direction":"Output"}]},"request":{"programId":"MAIN","rungs":[{"id":"r1","title":"Run","condition":"Start","outputVariable":"Run","outputKind":"OutputCoil","sourceRequirementIds":["REQ-1"]}]}}
""";
            JsonElement mismatch = await CallAsync(server, "plc_engineering_generate_ladder", new
            {
                payload = changedProjectPayload,
                persistArtifact = true
            });
            Assert.Equal("conflict", mismatch.GetProperty("status").GetString());
            Assert.Equal("E_PROJECT_CONFLICT", Assert.Single(mismatch.GetProperty("diagnostics").EnumerateArray()).GetProperty("code").GetString());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task EngineeringCapabilities_ReportsEvidenceWithoutClaimingTargetVerification()
    {
        var root = Path.Combine(Path.GetTempPath(), "plcmcp_capabilities_" + Guid.NewGuid().ToString("N"));
        try
        {
            var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root));
            var descriptor = Assert.Single(router.ToolDescriptors, tool => tool.Name == "plc_engineering_capabilities");
            Assert.True(descriptor.ReadOnly);
            Assert.False(descriptor.Destructive);

            var server = new McpServer(router);
            var partial = await CallAsync(server, "plc_engineering_capabilities", new { vendor = "Keyence", productLine = "KV" });
            Assert.False(partial.GetProperty("isError").GetBoolean());
            Assert.Equal("partial", partial.GetProperty("status").GetString());
            Assert.False(partial.GetProperty("identityComplete").GetBoolean());
            Assert.False(partial.GetProperty("exactTargetValidated").GetBoolean());
            Assert.False(partial.GetProperty("localInstallationChecked").GetBoolean());
            Assert.Contains(partial.GetProperty("diagnostics").EnumerateArray(),
                diagnostic => diagnostic.GetProperty("code").GetString() == "E_CAPABILITY_IDENTITY_INCOMPLETE");
            Assert.Contains(partial.GetProperty("capabilities").EnumerateArray(), capability =>
                capability.GetProperty("name").GetString() == "level1_boolean_simulation"
                && capability.GetProperty("status").GetString() == "Simulated"
                && capability.GetProperty("notes").GetString()!.Contains("TOF/TP", StringComparison.Ordinal)
                && capability.GetProperty("notes").GetString()!.Contains("CTU", StringComparison.Ordinal));
            Assert.Contains(partial.GetProperty("capabilities").EnumerateArray(), capability =>
                capability.GetProperty("name").GetString() == "project_json_artifact_store"
                && capability.GetProperty("notes").GetString()!.Contains("simulation results", StringComparison.Ordinal)
                && capability.GetProperty("notes").GetString()!.Contains("SVG previews", StringComparison.Ordinal));
            Assert.Contains(partial.GetProperty("capabilities").EnumerateArray(), capability =>
                capability.GetProperty("name").GetString() == "build_repair_agent"
                && capability.GetProperty("status").GetString() == "Experimental"
                && capability.GetProperty("notes").GetString()!.Contains("three rounds", StringComparison.OrdinalIgnoreCase)
                && capability.GetProperty("notes").GetString()!.Contains("not connected", StringComparison.Ordinal));
            Assert.Contains(partial.GetProperty("capabilities").EnumerateArray(), capability =>
                capability.GetProperty("name").GetString() == "native_ladder_project_generation"
                && capability.GetProperty("status").GetString() == "Unsupported");

            var exactTuple = await CallAsync(server, "plc_engineering_capabilities", new
            {
                vendor = "CODESYS",
                productLine = "Control Win",
                cpuModel = "provided-by-caller",
                engineeringSoftwareName = "CODESYS Development System",
                engineeringSoftwareVersion = "3.5.22.30",
                runtimeVersion = "provided-by-caller"
            });
            Assert.Equal("available", exactTuple.GetProperty("status").GetString());
            Assert.True(exactTuple.GetProperty("identityComplete").GetBoolean());
            Assert.False(exactTuple.GetProperty("exactTargetValidated").GetBoolean());
            Assert.Equal("CODESYS", exactTuple.GetProperty("target").GetProperty("vendor").GetString());

            var invalid = await CallAsync(server, "plc_engineering_capabilities", new { vendor = "Keyence", productLine = "KV", unexpected = true });
            Assert.Equal("invalid", invalid.GetProperty("status").GetString());
            Assert.Contains(invalid.GetProperty("diagnostics").EnumerateArray(),
                diagnostic => diagnostic.GetProperty("code").GetString() == "E_CAPABILITY_ARGUMENT");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CreateProject_PersistsImmutableDraftAndGetArtifactsReturnsStoredHash()
    {
        var root = Path.Combine(Path.GetTempPath(), "plcmcp_project_store_" + Guid.NewGuid().ToString("N"));
        try
        {
            var server = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            const string payload = """{"schemaVersion":"1.0","projectId":"demo-persist","name":"Demo","variables":[]}""";

            var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root + "_schema"));
            var artifactDescriptor = Assert.Single(router.ToolDescriptors, tool => tool.Name == "plc_engineering_get_artifacts");
            JsonElement artifactSchema = JsonSerializer.SerializeToElement(artifactDescriptor.InputSchema);
            JsonElement[] artifactBranches = artifactSchema.GetProperty("oneOf").EnumerateArray().ToArray();
            Assert.Equal(2, artifactBranches.Length);
            Assert.Equal("projectId", Assert.Single(artifactBranches[0].GetProperty("required").EnumerateArray()).GetString());
            Assert.Equal("payload", Assert.Single(artifactBranches[1].GetProperty("required").EnumerateArray()).GetString());

            var created = await CallAsync(server, "plc_engineering_create_project", new { payload });
            Assert.False(created.GetProperty("isError").GetBoolean());
            Assert.Equal("draft", created.GetProperty("status").GetString());
            Assert.True(created.GetProperty("workspacePersisted").GetBoolean());
            Assert.True(created.GetProperty("created").GetBoolean());
            string projectHash = created.GetProperty("projectSha256").GetString()!;
            string relativePath = created.GetProperty("workspacePath").GetString()!;
            Assert.StartsWith("projects/", relativePath, StringComparison.Ordinal);

            string storedPath = Path.Combine(root, "engineering-projects", relativePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(storedPath));
            Assert.Equal(projectHash, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(storedPath))).ToLowerInvariant());

            var restartedServer = new McpServer(new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root)));
            var artifacts = await CallAsync(restartedServer, "plc_engineering_get_artifacts", new { projectId = "demo-persist" });
            Assert.Equal("available", artifacts.GetProperty("status").GetString());
            var artifact = Assert.Single(artifacts.GetProperty("artifacts").EnumerateArray());
            Assert.True(artifact.GetProperty("persisted").GetBoolean());
            Assert.Equal(projectHash, artifact.GetProperty("sha256").GetString());

            var repeated = await CallAsync(server, "plc_engineering_create_project", new { payload });
            Assert.False(repeated.GetProperty("created").GetBoolean());

            var conflicting = await CallAsync(server, "plc_engineering_create_project", new
            {
                payload = """{"schemaVersion":"1.0","projectId":"demo-persist","name":"Changed","variables":[]}"""
            });
            Assert.Equal("conflict", conflicting.GetProperty("status").GetString());
            Assert.Contains(conflicting.GetProperty("diagnostics").EnumerateArray(),
                d => d.GetProperty("code").GetString() == "E_PROJECT_CONFLICT");
            Assert.Equal(projectHash, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(storedPath))).ToLowerInvariant());

            var invalid = await CallAsync(server, "plc_engineering_create_project", new
            {
                payload = """{"schemaVersion":"1.0","projectId":"invalid","name":"","variables":[]}"""
            });
            Assert.Equal("invalid", invalid.GetProperty("status").GetString());
            Assert.False(File.Exists(Path.Combine(root, "engineering-projects", "projects", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("invalid"))).ToLowerInvariant(), "project.json")));

            var unsupportedVersion = await CallAsync(server, "plc_engineering_create_project", new
            {
                payload = """{"schemaVersion":"99.0","projectId":"versioned","name":"Versioned","variables":[]}"""
            });
            Assert.Equal("invalid", unsupportedVersion.GetProperty("status").GetString());
            Assert.Contains(unsupportedVersion.GetProperty("diagnostics").EnumerateArray(),
                diagnostic => diagnostic.GetProperty("code").GetString() == "E_SCHEMA_VERSION");

            var nullEntry = await CallAsync(server, "plc_engineering_create_project", new
            {
                payload = """{"schemaVersion":"1.0","projectId":"null-entry","name":"Null entry","variables":[null]}"""
            });
            Assert.Equal("invalid", nullEntry.GetProperty("status").GetString());
            Assert.Contains(nullEntry.GetProperty("diagnostics").EnumerateArray(),
                diagnostic => diagnostic.GetProperty("code").GetString() == "E_NULL_ENTRY");

            File.WriteAllText(storedPath, "[]");
            var corrupt = await CallAsync(restartedServer, "plc_engineering_get_artifacts", new { projectId = "demo-persist" });
            Assert.Equal("invalid", corrupt.GetProperty("status").GetString());
            Assert.Contains(corrupt.GetProperty("diagnostics").EnumerateArray(),
                diagnostic => diagnostic.GetProperty("code").GetString() == "E_ARTIFACT_CORRUPT");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (Directory.Exists(root + "_schema")) Directory.Delete(root + "_schema", true);
        }
    }
}
