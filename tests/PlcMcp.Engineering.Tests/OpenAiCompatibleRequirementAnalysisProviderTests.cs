using System.Net;
using System.Text;
using System.Text.Json;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Requirements;

namespace PlcMcp.Engineering.Tests;

public sealed class OpenAiCompatibleRequirementAnalysisProviderTests
{
    [Fact]
    public async Task Provider_is_disabled_by_default_and_fails_closed_without_http_call()
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP call should not be attempted when disabled."));
        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(
            new OpenAiCompatibleRequirementProviderOptions
            {
                Endpoint = "https://llm.example.invalid/v1",
                Model = "gpt-test",
                ApiKey = "secret-key"
            },
            handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Press Start to run motor.")));

        Assert.Contains("disabled", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public void Options_from_environment_requires_explicit_enable_flag_and_validates_timeout()
    {
        var disabled = OpenAiCompatibleRequirementProviderOptions.FromEnvironment(_ => null);
        Assert.False(disabled.Enabled);

        var enabled = OpenAiCompatibleRequirementProviderOptions.FromEnvironment(name => name switch
        {
            "PLC_MCP_LLM_ENABLED" => "true",
            "PLC_MCP_LLM_ENDPOINT" => "https://llm.example.invalid/v1",
            "PLC_MCP_LLM_MODEL" => "gpt-test",
            "PLC_MCP_LLM_API_KEY" => "sk-test",
            "PLC_MCP_LLM_TIMEOUT_SECONDS" => "45",
            _ => null
        });
        Assert.True(enabled.Enabled);
        Assert.Equal("https://llm.example.invalid/v1", enabled.Endpoint);
        Assert.Equal("gpt-test", enabled.Model);
        Assert.Equal("sk-test", enabled.ApiKey);
        Assert.Equal(TimeSpan.FromSeconds(45), enabled.Timeout);

        Assert.Throws<ArgumentException>(() => OpenAiCompatibleRequirementProviderOptions.FromEnvironment(name => name switch
        {
            "PLC_MCP_LLM_TIMEOUT_SECONDS" => "not-an-int",
            _ => null
        }));
    }

    [Theory]
    [InlineData(null, "gpt-test", "sk-test", false)]
    [InlineData("file:///tmp/model", "gpt-test", "sk-test", false)]
    [InlineData("http://llm.example.invalid/v1", "gpt-test", "sk-test", false)]
    [InlineData("http://10.0.0.5:8080/v1", "gpt-test", "sk-test", false)]
    [InlineData("https://user:pass@llm.example.invalid/v1", "gpt-test", "sk-test", false)]
    [InlineData("https://llm.example.invalid/v1", "", "sk-test", false)]
    [InlineData("https://llm.example.invalid/v1", "gpt-test", "", false)]
    [InlineData("https://llm.example.invalid/v1", "gpt-test", "sk\r\nbad", false)]
    public async Task Provider_validates_configuration_before_http_call(
        string? endpoint,
        string? model,
        string? apiKey,
        bool allowEmptyApiKey)
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP call should not happen on invalid options."));
        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(
            new OpenAiCompatibleRequirementProviderOptions
            {
                Enabled = true,
                Endpoint = endpoint,
                Model = model,
                ApiKey = apiKey,
                AllowEmptyApiKey = allowEmptyApiKey
            },
            handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Start conveyor.")));
        Assert.Equal(0, handler.CallCount);
    }

    [Theory]
    [InlineData("http://llm.example.invalid/v1")]
    [InlineData("http://192.168.1.50:11434/v1")]
    public async Task Provider_rejects_remote_plaintext_http_endpoints_before_http_call(string remoteHttpEndpoint)
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP call should not happen on remote plaintext HTTP endpoint."));
        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(
            CreateValidOptions() with { Endpoint = remoteHttpEndpoint },
            handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run motor.")));

        Assert.Contains("loopback", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.CallCount);
    }

    [Theory]
    [InlineData("http://localhost:11434/v1/", "http://localhost:11434/v1/chat/completions")]
    [InlineData("http://127.0.0.1:8080/v1", "http://127.0.0.1:8080/v1/chat/completions")]
    [InlineData("http://[::1]:8080/v1", "http://[::1]:8080/v1/chat/completions")]
    public void Options_normalizes_loopback_http_and_full_https_endpoints(string inputEndpoint, string expectedEndpoint)
    {
        var loopbackOptions = new OpenAiCompatibleRequirementProviderOptions
        {
            Enabled = true,
            Endpoint = inputEndpoint,
            Model = "qwen2.5-coder",
            AllowEmptyApiKey = true
        };
        Assert.Equal(expectedEndpoint, loopbackOptions.ValidateAndResolveEndpoint().ToString());
    }

    [Fact]
    public void Options_preserves_query_on_full_https_chat_completions_endpoint()
    {
        var fullWithQuery = new OpenAiCompatibleRequirementProviderOptions
        {
            Enabled = true,
            Endpoint = "https://azure.example.invalid/openai/deployments/plc/chat/completions?api-version=2024-06-01",
            Model = "plc",
            ApiKey = "sk-test"
        };
        Assert.Equal(
            "https://azure.example.invalid/openai/deployments/plc/chat/completions?api-version=2024-06-01",
            fullWithQuery.ValidateAndResolveEndpoint().ToString());
    }

    [Fact]
    public async Task Provider_sends_versioned_system_prompt_auth_header_and_never_sends_confirmed_address_values()
    {
        string? capturedBody = null;
        string? capturedAuth = null;
        Uri? capturedUri = null;

        var handler = new FakeHttpMessageHandler(async (request, ct) =>
        {
            capturedUri = request.RequestUri;
            capturedAuth = request.Headers.Authorization?.ToString();
            capturedBody = await request.Content!.ReadAsStringAsync(ct);
            return FakeHttpMessageHandler.JsonResponse(WrapChatCompletion(ValidProposalJson()));
        });

        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(
            CreateValidOptions(),
            handler);

        var proposal = await provider.ProposeAsync(new RequirementAnalysisRequest(
            "Press Start to run conveyor.",
            Vendor: PlcVendor.Keyence,
            ProductLine: "KV",
            ConfirmedAddresses: new Dictionary<string, string> { ["StartButton"] = "X012" }));

        Assert.Equal("https://llm.example.invalid/v1/chat/completions", capturedUri?.ToString());
        Assert.Equal("Bearer sk-test-only", capturedAuth);
        Assert.NotNull(capturedBody);

        using var requestDoc = JsonDocument.Parse(capturedBody!);
        var root = requestDoc.RootElement;
        Assert.Equal("gpt-test", root.GetProperty("model").GetString());
        Assert.Equal(0.0, root.GetProperty("temperature").GetDouble());
        Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());

        var messages = root.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        string systemPrompt = messages[0].GetProperty("content").GetString()!;
        Assert.Contains(OpenAiCompatibleRequirementAnalysisProvider.PromptVersion, systemPrompt, StringComparison.Ordinal);
        Assert.Equal("plc-req-analysis.v1", OpenAiCompatibleRequirementAnalysisProvider.PromptVersion);
        Assert.Contains("NEVER infer", systemPrompt, StringComparison.Ordinal);

        string userContent = messages[1].GetProperty("content").GetString()!;
        Assert.Contains("StartButton", userContent, StringComparison.Ordinal);
        Assert.DoesNotContain("X012", userContent, StringComparison.Ordinal);
        Assert.Single(proposal.Requirements);
    }

    [Fact]
    public async Task Provider_omits_response_format_when_configured_off()
    {
        string? capturedBody = null;
        var handler = new FakeHttpMessageHandler(async (request, ct) =>
        {
            capturedBody = await request.Content!.ReadAsStringAsync(ct);
            return FakeHttpMessageHandler.JsonResponse(WrapChatCompletion(ValidProposalJson()));
        });

        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(
            CreateValidOptions() with { UseJsonObjectResponseFormat = false },
            handler);

        await provider.ProposeAsync(new RequirementAnalysisRequest("Run motor."));

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.False(doc.RootElement.TryGetProperty("response_format", out _));
    }

    [Fact]
    public async Task Provider_rejects_empty_overlarge_and_non_positive_cycle_requests_before_http_call()
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP call should not run for invalid requests."));
        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(CreateValidOptions(), handler);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("   ")));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest(new string('a', RequirementAnalyzer.MaximumSourceTextLength + 1))));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run motor.", TaskCycleMs: 0)));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Provider_rejects_oversized_request_metadata_address_symbols_and_total_payload_before_http_call()
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP call should not run for oversized requests."));

        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(
            CreateValidOptions() with { MaxItemsPerCollection = 3 },
            handler);

        string oversizedMetadata = new('m', OpenAiCompatibleRequirementProviderOptions.MaxMetadataFieldLength + 1);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run motor.", ProjectId: oversizedMetadata)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run motor.", ProjectName: oversizedMetadata)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run motor.", ProductLine: oversizedMetadata)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run motor.", CpuModel: oversizedMetadata)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run motor.", EngineeringSoftwareName: oversizedMetadata)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run motor.", EngineeringSoftwareVersion: oversizedMetadata)));

        string oversizedSymbol = new('s', OpenAiCompatibleRequirementProviderOptions.MaxConfirmedAddressSymbolLength + 1);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest(
                "Run motor.",
                ConfirmedAddresses: new Dictionary<string, string> { [oversizedSymbol] = "X0" })));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest(
                "Run motor.",
                ConfirmedAddresses: new Dictionary<string, string>
                {
                    ["S1"] = "X1",
                    ["S2"] = "X2",
                    ["S3"] = "X3",
                    ["S4"] = "X4"
                })));

        using var tightPayloadProvider = new OpenAiCompatibleRequirementAnalysisProvider(
            CreateValidOptions() with { MaxRequestBytes = 1024 },
            handler);
        var payloadEx = await Assert.ThrowsAsync<ArgumentException>(() =>
            tightPayloadProvider.ProposeAsync(new RequirementAnalysisRequest("Run motor.")));
        Assert.Contains("byte limit", payloadEx.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Provider_honors_pre_cancelled_and_in_flight_cancellation()
    {
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return FakeHttpMessageHandler.JsonResponse(WrapChatCompletion(ValidProposalJson()));
        });
        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(CreateValidOptions(), handler);

        using var preCts = new CancellationTokenSource();
        preCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run."), preCts.Token));
        Assert.Equal(0, handler.CallCount);

        using var inFlightCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run."), inFlightCts.Token));
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task Provider_throws_timeout_exception_when_endpoint_exceeds_timeout()
    {
        var handler = new FakeHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return FakeHttpMessageHandler.JsonResponse(WrapChatCompletion(ValidProposalJson()));
        });
        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(
            CreateValidOptions() with { Timeout = TimeSpan.FromMilliseconds(40) },
            handler);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run motor.")));

        Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Provider_rejects_oversized_http_responses_by_header_or_streaming_body()
    {
        var oversizedHeaderHandler = new FakeHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new string('x', 5000), Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        });

        using var headerProvider = new OpenAiCompatibleRequirementAnalysisProvider(
            CreateValidOptions() with { MaxResponseBytes = 1024 },
            oversizedHeaderHandler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            headerProvider.ProposeAsync(new RequirementAnalysisRequest("Run motor.")));

        var chunkedOversizedHandler = new FakeHttpMessageHandler((_, _) =>
        {
            var stream = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 2048)));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream)
            };
            return Task.FromResult(response);
        });

        using var streamProvider = new OpenAiCompatibleRequirementAnalysisProvider(
            CreateValidOptions() with { MaxResponseBytes = 1024 },
            chunkedOversizedHandler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            streamProvider.ProposeAsync(new RequirementAnalysisRequest("Run motor.")));
    }

    [Fact]
    public async Task Provider_rejects_http_error_without_exposing_echoed_api_key_or_error_body()
    {
        const string secretKey = "sk-super-secret-value";
        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(
                    "{\"error\":{\"message\":\"Rejected Authorization: Bearer sk-super-secret-value\"}}",
                    Encoding.UTF8,
                    "application/json")
            }));

        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(
            CreateValidOptions() with { ApiKey = secretKey },
            handler);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run motor.")));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.DoesNotContain(secretKey, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Bearer", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Rejected Authorization", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"choices\":[]}")]
    [InlineData("{\"choices\":[{\"finish_reason\":\"length\",\"message\":{\"content\":\"{}\"}}]}") ]
    [InlineData("{\"choices\":[{\"finish_reason\":\"content_filter\",\"message\":{\"content\":\"{}\"}}]}") ]
    [InlineData("{\"choices\":[{\"message\":{\"content\":\"\"}}]}") ]
    [InlineData("{\"choices\":[{\"message\":{\"content\":\"```json\\n{}\\n``` trailing\"}}]}") ]
    public async Task Provider_rejects_malformed_truncated_filtered_or_empty_envelopes(string rawEnvelope)
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(FakeHttpMessageHandler.JsonResponse(rawEnvelope)));
        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(CreateValidOptions(), handler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run motor.")));
    }

    [Theory]
    [InlineData("{\"unexpectedField\":123}")]
    [InlineData("{\"variables\":[{\"symbol\":\"Start\",\"dataType\":0}]}")]
    [InlineData("{\"variables\":[{\"symbol\":\"Start\",\"dataType\":\"UnknownType\"}]}")]
    [InlineData("{\"variables\":[{\"symbol\":\"Start\",\"dataType\":\"Bool\",\"initialValue\":{\"nested\":true}}]}")]
    public async Task Provider_rejects_unknown_fields_invalid_enums_and_non_scalar_initial_values(string innerProposalJson)
    {
        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(FakeHttpMessageHandler.JsonResponse(WrapChatCompletion(innerProposalJson))));
        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(CreateValidOptions(), handler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run motor.")));
    }

    [Fact]
    public async Task Provider_rejects_collections_exceeding_configured_bound()
    {
        string manyQuestions = string.Join(",", Enumerable.Range(0, 5).Select(i => $"\"Q{i}\""));
        string innerJson = $"{{\"clarificationQuestions\":[{manyQuestions}]}}";
        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(FakeHttpMessageHandler.JsonResponse(WrapChatCompletion(innerJson))));

        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(
            CreateValidOptions() with { MaxItemsPerCollection = 3 },
            handler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.ProposeAsync(new RequirementAnalysisRequest("Run motor.")));
    }

    [Fact]
    public async Task Provider_accepts_fenced_json_and_text_part_arrays()
    {
        string fenced = $"```json\n{ValidProposalJson()}\n```";
        string envelope = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    finish_reason = "stop",
                    message = new
                    {
                        content = new[]
                        {
                            new { type = "text", text = fenced }
                        }
                    }
                }
            }
        });

        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(FakeHttpMessageHandler.JsonResponse(envelope)));
        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(CreateValidOptions(), handler);

        var proposal = await provider.ProposeAsync(new RequirementAnalysisRequest("Press Start to run conveyor."));

        Assert.Single(proposal.Requirements);
        Assert.Single(proposal.Variables);
        Assert.Empty(proposal.Alarms);
    }

    [Fact]
    public async Task Provider_strips_inferred_addresses_vendor_mappings_vendor_extensions_and_trace_links()
    {
        const string disobedientProposalJson = """
            {
              "description": "Conveyor draft",
              "requirements": [
                {
                  "id": "r1",
                  "title": "Run conveyor",
                  "sourceText": "Press Start to run conveyor.",
                  "category": "Sequence",
                  "expectedBehavior": "Conveyor runs when Start is pressed.",
                  "traceLinks": ["llm-invented-link"]
                }
              ],
              "variables": [
                {
                  "symbol": "StartButton",
                  "dataType": "Bool",
                  "direction": "Input",
                  "address": "X0",
                  "sourceRequirementIds": ["r1"],
                  "vendorMapping": { "keyence": "R000", "siemens": "%I0.0" }
                }
              ],
              "devices": [
                {
                  "id": "d1",
                  "name": "MainConveyor",
                  "kind": "Conveyor",
                  "commandVariables": [],
                  "feedbackVariables": [],
                  "vendorExtensions": { "vendorBlock": "KV_RUN" }
                }
              ]
            }
            """;

        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(FakeHttpMessageHandler.JsonResponse(WrapChatCompletion(disobedientProposalJson))));
        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(CreateValidOptions(), handler);

        var proposal = await provider.ProposeAsync(new RequirementAnalysisRequest("Press Start to run conveyor."));

        Assert.Null(proposal.Variables.Single().Address);
        Assert.Empty(proposal.Variables.Single().VendorMapping);
        Assert.Empty(proposal.Devices.Single().VendorExtensions);
        Assert.Empty(proposal.Requirements.Single().TraceLinks);
    }

    [Fact]
    public async Task Provider_works_under_authoritative_RequirementAnalyzer()
    {
        const string proposalJson = """
            {
              "description": "Emergency stop conveyor",
              "requirements": [
                {
                  "id": "r-estop",
                  "title": "Emergency stop",
                  "description": "Stop conveyor when E-stop is active.",
                  "sourceText": "急停按下时立即停止输送机",
                  "category": "SafetyRelated",
                  "priority": 1,
                  "expectedBehavior": "Stop MotorRun output immediately."
                }
              ],
              "variables": [
                {
                  "symbol": "EStopInput",
                  "dataType": "Bool",
                  "direction": "Input",
                  "address": "X99",
                  "sourceRequirementIds": ["r-estop"],
                  "safetyClassification": "安全相关待审核"
                },
                {
                  "symbol": "MotorRun",
                  "dataType": "Bool",
                  "direction": "Output",
                  "sourceRequirementIds": ["r-estop"]
                }
              ],
              "clarificationQuestions": [
                "Confirm E-stop contact polarity (NC/NO)."
              ]
            }
            """;

        var handler = new FakeHttpMessageHandler((_, _) =>
            Task.FromResult(FakeHttpMessageHandler.JsonResponse(WrapChatCompletion(proposalJson))));
        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(CreateValidOptions(), handler);
        var analyzer = new RequirementAnalyzer(provider);

        var result = await analyzer.AnalyzeAsync(new RequirementAnalysisRequest(
            "急停按下时立即停止输送机",
            Vendor: PlcVendor.Keyence,
            ProductLine: "KV",
            ConfirmedAddresses: new Dictionary<string, string> { ["EStopInput"] = "X001" }));

        Assert.Equal("REQ-001", result.Project.Requirements.Single().Id);
        Assert.Contains(result.Project.Requirements.Single().TraceLinks, x => x.StartsWith("request:sha256:", StringComparison.Ordinal));
        Assert.Equal("X001", result.Project.Variables.Single(v => v.Symbol == "EStopInput").Address);
        Assert.Null(result.Project.Variables.Single(v => v.Symbol == "MotorRun").Address);
        Assert.True(result.RequiresEngineerReview);
        Assert.True(result.RequiresSafetyReview);
        Assert.False(result.NativeVendorArtifactGenerated);
        Assert.Contains(result.ClarificationQuestions, q => q.Contains("Confirm E-stop contact polarity", StringComparison.Ordinal));
        Assert.Contains(result.ClarificationQuestions, q => q.Contains("qualified engineer", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, d => d.Code == "REQ_SAFETY_REVIEW");
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == Models.DiagnosticSeverity.Error);
    }

    private static OpenAiCompatibleRequirementProviderOptions CreateValidOptions() => new()
    {
        Enabled = true,
        Endpoint = "https://llm.example.invalid/v1",
        Model = "gpt-test",
        ApiKey = "sk-test-only"
    };

    private static string WrapChatCompletion(string proposalJson) => JsonSerializer.Serialize(new
    {
        choices = new[]
        {
            new
            {
                finish_reason = "stop",
                message = new
                {
                    role = "assistant",
                    content = proposalJson
                }
            }
        }
    });

    private static string ValidProposalJson() => """
        {
          "description": "Conveyor start control",
          "requirements": [
            {
              "id": "r1",
              "title": "Start conveyor",
              "description": "Start conveyor when button is pressed.",
              "sourceText": "Press Start to run conveyor.",
              "category": "Sequence",
              "priority": 2,
              "expectedBehavior": "Set MotorRun true."
            }
          ],
          "variables": [
            {
              "symbol": "StartButton",
              "dataType": "Bool",
              "direction": "Input",
              "address": null,
              "sourceRequirementIds": ["r1"]
            }
          ],
          "clarificationQuestions": [
            "Confirm stop button behavior."
          ]
        }
        """;

    private sealed class FakeHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return responder(request, cancellationToken);
        }

        public static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
            new(statusCode)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
    }
}
