using System.Net;
using System.Text;
using System.Text.Json;
using PlcMcp.Adapters;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Requirements;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

public sealed class EngineeringLlmMcpTests
{
    [Fact]
    public async Task Structured_mode_is_default_and_does_not_call_configured_provider()
    {
        string root = CreateTempRoot();
        var provider = new CountingProvider(Proposal());
        var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root), provider, enableEnvironmentRequirementProvider: false);
        try
        {
            JsonElement response = await CallAsync(new McpServer(router), "plc_engineering_analyze_requirements", new
            {
                payload = StructuredPayload()
            });

            Assert.False(response.GetProperty("isError").GetBoolean());
            Assert.Equal("draft", response.GetProperty("status").GetString());
            Assert.Equal("structured", response.GetProperty("analysisMode").GetString());
            Assert.Equal("structured_proposal", response.GetProperty("provider").GetString());
            Assert.Equal(0, provider.CallCount);
        }
        finally
        {
            await router.DisposeAsync();
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Llm_mode_uses_configured_provider_and_returns_prompt_model_and_normalized_draft()
    {
        string root = CreateTempRoot();
        string? capturedRequestBody = null;
        var handler = new FakeHttpMessageHandler(async (request, cancellationToken) =>
        {
            capturedRequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            string proposalJson = EngineeringJson.Serialize(Proposal());
            string responseJson = JsonSerializer.Serialize(new
            {
                choices = new[] { new { finish_reason = "stop", message = new { content = proposalJson } } }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });
        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(
            new OpenAiCompatibleRequirementProviderOptions
            {
                Enabled = true,
                Endpoint = "https://llm.example.invalid/v1",
                Model = "test-model",
                ApiKey = "test-secret"
            },
            handler);
        var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root), provider, enableEnvironmentRequirementProvider: false);
        try
        {
            JsonElement response = await CallAsync(new McpServer(router), "plc_engineering_analyze_requirements", new
            {
                payload = LlmPayload()
            });

            Assert.False(response.GetProperty("isError").GetBoolean());
            Assert.Equal("draft", response.GetProperty("status").GetString());
            Assert.Equal("llm", response.GetProperty("analysisMode").GetString());
            Assert.Equal("openai_compatible", response.GetProperty("provider").GetString());
            Assert.Equal("test-model", response.GetProperty("model").GetString());
            Assert.Equal(OpenAiCompatibleRequirementAnalysisProvider.PromptVersion, response.GetProperty("promptVersion").GetString());
            Assert.Equal("llm-project", response.GetProperty("project").GetProperty("projectId").GetString());
            Assert.Single(response.GetProperty("project").GetProperty("requirements").EnumerateArray());
            Assert.Contains(response.GetProperty("clarificationQuestions").EnumerateArray(),
                question => question.GetString()!.Contains("CPU model", StringComparison.Ordinal));
            Assert.Null(response.GetProperty("project").GetProperty("variables")[0].GetProperty("address").GetString());
            Assert.Empty(response.GetProperty("project").GetProperty("variables")[0].GetProperty("vendorMapping").EnumerateObject());

            using var body = JsonDocument.Parse(capturedRequestBody!);
            string userMessage = body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            Assert.Contains("Start conveyor", userMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("X999", userMessage, StringComparison.Ordinal);
        }
        finally
        {
            await router.DisposeAsync();
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Llm_mode_fails_closed_when_provider_is_not_configured()
    {
        string root = CreateTempRoot();
        var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root), enableEnvironmentRequirementProvider: false);
        try
        {
            JsonElement response = await CallAsync(new McpServer(router), "plc_engineering_analyze_requirements", new
            {
                payload = LlmPayload()
            });

            Assert.False(response.GetProperty("isError").GetBoolean());
            Assert.Equal("invalid", response.GetProperty("status").GetString());
            Assert.Contains(response.GetProperty("diagnostics").EnumerateArray(), diagnostic =>
                diagnostic.GetProperty("code").GetString() == "E_LLM_PROVIDER_DISABLED");
        }
        finally
        {
            await router.DisposeAsync();
            DeleteTempRoot(root);
        }
    }

    [Fact]
    public async Task Llm_provider_failure_is_sanitized_and_unknown_arguments_are_rejected()
    {
        string root = CreateTempRoot();
        var provider = new ThrowingProvider("Provider echoed Bearer secret-value");
        var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(root), provider, enableEnvironmentRequirementProvider: false);
        try
        {
            var server = new McpServer(router);
            JsonElement failed = await CallAsync(server, "plc_engineering_analyze_requirements", new { payload = LlmPayload() });
            Assert.False(failed.GetProperty("isError").GetBoolean());
            Assert.Equal("failed", failed.GetProperty("status").GetString());
            Assert.DoesNotContain("secret-value", failed.GetRawText(), StringComparison.Ordinal);
            Assert.Equal(1, provider.CallCount);

            JsonElement unknown = await CallAsync(server, "plc_engineering_analyze_requirements", new { payload = LlmPayload(), apiKey = "must-not-be-accepted" });
            Assert.False(unknown.GetProperty("isError").GetBoolean());
            Assert.Equal("invalid", unknown.GetProperty("status").GetString());
            Assert.Contains(unknown.GetProperty("diagnostics").EnumerateArray(), diagnostic =>
                diagnostic.GetProperty("code").GetString() == "E_WORKFLOW_ARGUMENT");

            JsonElement payloadCredential = await CallAsync(server, "plc_engineering_analyze_requirements", new
            {
                payload = "{\"analysisMode\":\"llm\",\"apiKey\":\"must-not-be-accepted\",\"request\":{\"sourceText\":\"Start conveyor\"}}"
            });
            Assert.False(payloadCredential.GetProperty("isError").GetBoolean());
            Assert.Equal("invalid", payloadCredential.GetProperty("status").GetString());
            Assert.Equal(1, provider.CallCount);
        }
        finally
        {
            await router.DisposeAsync();
            DeleteTempRoot(root);
        }
    }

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
        using var document = JsonDocument.Parse(output.ToString());
        return document.RootElement.GetProperty("result").Clone();
    }

    private static string StructuredPayload() => JsonSerializer.Serialize(new
    {
        request = new { sourceText = "Start conveyor", projectId = "structured-project", projectName = "Structured" },
        proposal = new
        {
            requirements = new[] { new { title = "Start motor", sourceText = "Start conveyor", category = "Sequence", expectedBehavior = "Motor runs" } },
            variables = Array.Empty<object>(),
            devices = Array.Empty<object>(),
            stateMachines = Array.Empty<object>(),
            interlocks = Array.Empty<object>(),
            alarms = Array.Empty<object>(),
            clarificationQuestions = Array.Empty<string>()
        }
    });

    private static string LlmPayload() => """
        {"analysisMode":"llm","request":{"sourceText":"Start conveyor","projectId":"llm-project","projectName":"LLM Conveyor"}}
        """;

    private static RequirementAnalysisProposal Proposal() => new(
        new[]
        {
            new EngineeringRequirement
            {
                Id = "REQ-1",
                Title = "Start motor",
                Description = "The motor starts when requested.",
                SourceText = "Start conveyor",
                Category = RequirementCategory.Sequence,
                ExpectedBehavior = "The conveyor motor runs."
            }
        },
        new[]
        {
            new EngineeringVariable
            {
                Symbol = "StartButton",
                DataType = PlcDataType.Bool,
                Direction = EngineeringVariableDirection.Input,
                Address = "X999",
                VendorMapping = new Dictionary<string, string> { ["example"] = "unsafe" },
                SourceRequirementIds = new[] { "REQ-1" }
            }
        },
        Array.Empty<EngineeringDevice>(),
        Array.Empty<StateMachine>(),
        Array.Empty<InterlockDefinition>(),
        Array.Empty<AlarmDefinition>(),
        new[] { "Confirm exact CPU and IDE versions." });

    private static string CreateTempRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "plcmcp_llm_mcp_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteTempRoot(string root)
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private sealed class CountingProvider(RequirementAnalysisProposal proposal) : IRequirementAnalysisProvider
    {
        public int CallCount { get; private set; }

        public Task<RequirementAnalysisProposal> ProposeAsync(RequirementAnalysisRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult(proposal);
        }
    }

    private sealed class ThrowingProvider(string message) : IRequirementAnalysisProvider
    {
        public int CallCount { get; private set; }

        public Task<RequirementAnalysisProposal> ProposeAsync(RequirementAnalysisRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            throw new InvalidOperationException(message);
        }
    }

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendAsync) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => sendAsync(request, cancellationToken);
    }
}
