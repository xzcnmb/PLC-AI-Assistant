using System.Text.Json;
using PlcMcp.Engineering.Domain;
using PlcMcp.Engineering.Requirements;

namespace PlcMcp.Engineering.Tests;

public sealed class EngineeringJsonSchemaRuntimeTests
{
    [Fact]
    public void Project_schema_accepts_valid_payload_and_reports_nested_type_errors()
    {
        const string valid = """{"schemaVersion":"1.0","projectId":"demo","name":"Demo","variables":[{"symbol":"Start","dataType":"Bool"}]}""";
        EngineeringSchemaValidationResult accepted = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Project, valid);
        Assert.True(accepted.Passed);
        Assert.Empty(accepted.Diagnostics);

        const string invalid = """{"schemaVersion":"1.0","projectId":"demo","name":"Demo","variables":[{"symbol":"Start","dataType":42}]}""";
        EngineeringSchemaValidationResult rejected = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Project, invalid);
        Assert.False(rejected.Passed);
        Assert.Contains(rejected.Diagnostics, diagnostic => diagnostic.Code == "E_SCHEMA_TYPE" && diagnostic.Path == "/variables/0/dataType");
    }

    [Fact]
    public void Ladder_schema_rejects_unknown_fields_and_accepts_known_element_kinds()
    {
        const string valid = """{"schemaVersion":"1.0","programId":"ladder-demo","networks":[{"id":"N1","nodes":[{"id":"C1","kind":"NormallyOpenContact","variable":"Start"},{"id":"Y1","kind":"OutputCoil","variable":"Run"}],"connections":[] }]}""";
        Assert.True(EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Ladder, valid).Passed);

        const string invalid = """{"schemaVersion":"1.0","programId":"ladder-demo","unexpected":true}""";
        EngineeringSchemaValidationResult rejected = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Ladder, invalid);
        Assert.False(rejected.Passed);
        Assert.Contains(rejected.Diagnostics, diagnostic => diagnostic.Code == "E_SCHEMA_ADDITIONAL_PROPERTY" && diagnostic.Path == "/unexpected");
    }

    [Fact]
    public void Requirement_proposal_schema_resolves_references_without_network_access()
    {
        const string valid = """{"requirements":[],"variables":[{"symbol":"Start","dataType":"Bool"}],"devices":[],"stateMachines":[],"interlocks":[],"alarms":[],"clarificationQuestions":[],"description":"draft"}""";
        Assert.True(EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.RequirementAnalysisProposal, valid).Passed);

        const string invalid = """{"requirements":[],"variables":[{"symbol":"Start","dataType":"Boolean"}],"devices":[],"stateMachines":[],"interlocks":[],"alarms":[],"clarificationQuestions":[]}""";
        EngineeringSchemaValidationResult rejected = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.RequirementAnalysisProposal, invalid);
        Assert.False(rejected.Passed);
        Assert.Contains(rejected.Diagnostics, diagnostic => diagnostic.Code == "E_SCHEMA_ENUM" && diagnostic.Path == "/variables/0/dataType");
    }

    [Fact]
    public async Task Requirement_proposal_omitted_collections_keep_provider_empty_defaults()
    {
        Assert.True(EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.RequirementAnalysisProposal, "{}").Passed);
        const string partial = """{"variables":[{"symbol":"Start","dataType":"Bool"}]}""";
        Assert.True(EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.RequirementAnalysisProposal, partial).Passed);

        using var provider = new OpenAiCompatibleRequirementAnalysisProvider(
            new OpenAiCompatibleRequirementProviderOptions
            {
                Enabled = true,
                Endpoint = "https://llm.example.invalid/v1",
                Model = "schema-test",
                ApiKey = "test-only"
            },
            new ProposalHandler(partial));

        RequirementAnalysisProposal proposal = await provider.ProposeAsync(new RequirementAnalysisRequest("Review Start input."));
        Assert.Single(proposal.Variables);
        Assert.Empty(proposal.Requirements);
        Assert.Empty(proposal.Devices);
        Assert.Empty(proposal.StateMachines);
        Assert.Empty(proposal.Interlocks);
        Assert.Empty(proposal.Alarms);
        Assert.Empty(proposal.ClarificationQuestions);
    }

    [Fact]
    public void Requirement_proposal_optional_collections_remain_strict_when_present()
    {
        const string nestedUnknown = """{"variables":[{"symbol":"Start","dataType":"Bool","unexpected":true}]}""";
        EngineeringSchemaValidationResult unknown = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.RequirementAnalysisProposal, nestedUnknown);
        Assert.False(unknown.Passed);
        Assert.Contains(unknown.Diagnostics, diagnostic => diagnostic.Code == "E_SCHEMA_ADDITIONAL_PROPERTY" && diagnostic.Path == "/variables/0/unexpected");

        const string wrongType = """{"variables":42}""";
        EngineeringSchemaValidationResult invalidType = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.RequirementAnalysisProposal, wrongType);
        Assert.False(invalidType.Passed);
        Assert.Contains(invalidType.Diagnostics, diagnostic => diagnostic.Code == "E_SCHEMA_TYPE" && diagnostic.Path == "/variables");
    }

    [Fact]
    public void Invalid_json_and_unsupported_kinds_return_stable_sanitized_diagnostics()
    {
        EngineeringSchemaValidationResult invalidJson = EngineeringJsonSchemaValidator.Validate(EngineeringSchemaKind.Project, "{");
        Assert.False(invalidJson.Passed);
        Assert.Equal("E_SCHEMA_JSON_INVALID", Assert.Single(invalidJson.Diagnostics).Code);

        using JsonDocument document = JsonDocument.Parse("{}");
        EngineeringSchemaValidationResult unsupported = EngineeringJsonSchemaValidator.Validate((EngineeringSchemaKind)99, document.RootElement);
        Assert.False(unsupported.Passed);
        Assert.Equal("E_SCHEMA_KIND_UNSUPPORTED", Assert.Single(unsupported.Diagnostics).Code);
    }

    private sealed class ProposalHandler(string proposalJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content = proposalJson } } }
                }), System.Text.Encoding.UTF8, "application/json")
            });
    }
}
