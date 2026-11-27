using System.Text.Json;
using System.Text.Json.Nodes;
using PlcMcp.Adapters;
using PlcMcp.Adapters.Protocols;
using PlcMcp.Contracts.Models;
using PlcMcp.Server.Governance;
using PlcMcp.Server.Mcp;

namespace PlcMcp.Tests;

/// <summary>
/// MCP registration and end-to-end wiring of the read-only plc_opcua_browse tool over the
/// shared signed+encrypted loopback server: tools/list schema and annotations, structural-only
/// browse success, pre-connection argument and target rejection, budget enforcement and the
/// certificate gate. The adapter's PKI root is process wide, so this class joins the OPC UA
/// collection and keeps the PLCMCP_OPCUA_PKI_ROOT assignment scoped per test.
/// </summary>
[Collection(OpcUaLoopbackFixture.Name)]
public sealed class OpcUaBrowseMcpTests(OpcUaLoopbackFixture fx)
{
    private const string Tool = "plc_opcua_browse";

    // ---------------- host and response helpers ----------------

    private static string TempDir() =>
        Path.Combine(Path.GetTempPath(), "plcmcp-browse-" + Guid.NewGuid().ToString("N")[..10]);

    private PlcRuntimeHost LoopbackHost() => ConfiguredPlcComposition.Create(new(1,
    [
        new("opcua-fx", PlcVendor.Beckhoff, "CX9020",
            new("127.0.0.1", fx.Port, TransportKind.OpcUa, TimeoutMs: 20000,
                EndpointUrl: fx.Url, OpcUaUseSecurity: true),
            [new("Line", $"ns={fx.NamespaceIndex};i={OpcUaLoopbackFixture.NodeInt32}", PlcDataType.String)]),
        new("modbus-fx", PlcVendor.Generic, "fixture",
            new("127.0.0.1", 502, TransportKind.ModbusTcp, TimeoutMs: 2000),
            [new("HR100", "HR100", PlcDataType.Int16)])
    ]));

    private static async Task<T> WithPkiAsync<T>(string pkiRoot, Func<Task<T>> action)
    {
        string original = Environment.GetEnvironmentVariable(OpcUaReadAdapter.PkiRootVariable) ?? "";
        Environment.SetEnvironmentVariable(OpcUaReadAdapter.PkiRootVariable, pkiRoot);
        try
        {
            return await action();
        }
        finally
        {
            Environment.SetEnvironmentVariable(OpcUaReadAdapter.PkiRootVariable, original);
        }
    }

    private static JsonObject CallToNode(object raw) =>
        JsonSerializer.SerializeToNode(raw)!.AsObject();

    private static string FirstTextContent(JsonObject node) =>
        node["content"]!.AsArray()[0]!["text"]!.GetValue<string>();

    // ---------------- tools/list registration ----------------

    [Fact]
    public void Router_ExposesSchemaAndAnnotations()
    {
        var router = new McpToolRouter(LoopbackHost(), new ServerGovernanceServices(TempDir()));

        var descriptor = Assert.Single(router.ToolDescriptors, t => t.Name == Tool);
        Assert.True(descriptor.ReadOnly);
        Assert.False(descriptor.Destructive);
        Assert.True(descriptor.Annotations.ReadOnlyHint);
        Assert.False(descriptor.Annotations.DestructiveHint);
        Assert.False(descriptor.Annotations.OpenWorldHint);

        var schema = JsonSerializer.SerializeToNode(descriptor.InputSchema, JsonRpc.SerializerOptions)!.AsObject();
        Assert.Equal("object", schema["type"]!.GetValue<string>());
        var required = schema["required"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(["targetId"], required);

        var properties = schema["properties"]!.AsObject();
        Assert.Contains("i=85", properties["nodeId"]?["description"]?.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(1, properties["maxDepth"]?["minimum"]?.GetValue<int>());
        Assert.Equal(4, properties["maxDepth"]?["maximum"]?.GetValue<int>());
        Assert.Equal(1, properties["maxNodes"]?["minimum"]?.GetValue<int>());
        Assert.Equal(500, properties["maxNodes"]?["maximum"]?.GetValue<int>());
    }

    // ---------------- browse success (structural metadata only) ----------------

    [Fact]
    public async Task Browse_ReturnsStructuralMetadataWithoutNodeValues()
    {
        var router = new McpToolRouter(LoopbackHost(), new ServerGovernanceServices(TempDir()));
        using var args = JsonDocument.Parse("""{"targetId":"opcua-fx"}""");

        object raw = await WithPkiAsync(fx.TrustedClientRoot,
            () => router.CallToolAsync(Tool, args.RootElement.Clone(), CancellationToken.None));

        var node = CallToNode(raw);
        Assert.False(node["isError"]!.GetValue<bool>(), FirstTextContent(node));

        var payload = JsonNode.Parse(FirstTextContent(node))!;
        Assert.Equal("opcua-fx", payload["targetId"]!.GetValue<string>());
        Assert.Equal("i=85", payload["startNodeId"]!.GetValue<string>());
        Assert.Equal(1, payload["maxDepth"]!.GetValue<int>());
        Assert.Equal(100, payload["maxNodes"]!.GetValue<int>());

        var browse = payload["browse"]!.AsObject();
        var nodes = browse["nodes"]!.AsArray();
        Assert.NotEmpty(nodes);
        Assert.False(browse["truncated"]!.GetValue<bool>());

        // Structural metadata only: no entry may smuggle a Node Value attribute.
        foreach (var entry in nodes)
        {
            var structured = Assert.IsType<JsonObject>(entry);
            Assert.False(structured.ContainsKey("value"));
        }
    }

    // ---------------- target gating (before any connection) ----------------

    [Fact]
    public async Task Browse_UnknownTarget_IsErrorWithoutConnecting()
    {
        var router = new McpToolRouter(LoopbackHost(), new ServerGovernanceServices(TempDir()));
        using var args = JsonDocument.Parse("""{"targetId":"ghost"}""");

        var node = CallToNode(await router.CallToolAsync(Tool, args.RootElement.Clone(), CancellationToken.None));

        Assert.True(node["isError"]!.GetValue<bool>(), FirstTextContent(node));
        Assert.Contains("Unknown target 'ghost'", FirstTextContent(node), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Browse_NonOpcUaTarget_IsRejectedBeforeConnecting()
    {
        var router = new McpToolRouter(LoopbackHost(), new ServerGovernanceServices(TempDir()));
        using var args = JsonDocument.Parse("""{"targetId":"modbus-fx"}""");

        var node = CallToNode(await router.CallToolAsync(Tool, args.RootElement.Clone(), CancellationToken.None));

        Assert.True(node["isError"]!.GetValue<bool>(), FirstTextContent(node));
        Assert.Contains("OPC UA", FirstTextContent(node), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Browse_SimulationManifestTarget_IsRejected()
    {
        var router = new McpToolRouter(DefaultPlcComposition.Create(), new ServerGovernanceServices(TempDir()));
        using var list = JsonDocument.Parse("{}");
        var targets = CallToNode(await router.CallToolAsync("plc_list_targets", list.RootElement, CancellationToken.None));
        var simulationId = targets["targets"]!.AsArray()
            .Select(t => t!.AsObject())
            .First(t => t["isSimulation"]!.GetValue<bool>())["id"]!.GetValue<string>();

        using var args = JsonDocument.Parse(JsonSerializer.Serialize(new { targetId = simulationId }));
        var node = CallToNode(await router.CallToolAsync(Tool, args.RootElement.Clone(), CancellationToken.None));

        Assert.True(node["isError"]!.GetValue<bool>(), FirstTextContent(node));
        Assert.Contains("OPC UA", FirstTextContent(node), StringComparison.OrdinalIgnoreCase);
    }

    // ---------------- argument budgets (before any connection) ----------------

    [Theory]
    [InlineData("""{"targetId":"opcua-fx","maxDepth":5}""", "maxDepth")]
    [InlineData("""{"targetId":"opcua-fx","maxDepth":0}""", "maxDepth")]
    [InlineData("""{"targetId":"opcua-fx","maxDepth":"two"}""", "maxDepth")]
    [InlineData("""{"targetId":"opcua-fx","maxNodes":0}""", "maxNodes")]
    [InlineData("""{"targetId":"opcua-fx","maxNodes":501}""", "maxNodes")]
    [InlineData("""{"targetId":"opcua-fx","maxNodes":true}""", "maxNodes")]
    [InlineData("""{"targetId":"opcua-fx","nodeId":85}""", "nodeId")]
    [InlineData("""{"targetId":"opcua-fx","nodeId":""}""", "nodeId")]
    [InlineData("""{"targetId":"opcua-fx","nodeId":"not-a-node-id"}""", "nodeId")]
    [InlineData("""{}""", "targetId")]
    public async Task Browse_InvalidArgumentsFailBeforeTheAdapterRuns(string json, string parameter)
    {
        var router = new McpToolRouter(LoopbackHost(), new ServerGovernanceServices(TempDir()));
        using var args = JsonDocument.Parse(json);

        var node = CallToNode(await router.CallToolAsync(Tool, args.RootElement.Clone(), CancellationToken.None));

        Assert.True(node["isError"]!.GetValue<bool>(), FirstTextContent(node));
        var text = FirstTextContent(node);
        if (parameter.Length > 0)
        {
            Assert.Contains(parameter, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---------------- certificate gate ----------------

    [Fact]
    public async Task Browse_UntrustedServerCertificateFailsClosed()
    {
        var router = new McpToolRouter(LoopbackHost(), new ServerGovernanceServices(TempDir()));
        using var args = JsonDocument.Parse("""{"targetId":"opcua-fx"}""");

        object raw = await WithPkiAsync(fx.UntrustedClientRoot,
            () => router.CallToolAsync(Tool, args.RootElement.Clone(), CancellationToken.None));

        var node = CallToNode(raw);
        Assert.True(node["isError"]!.GetValue<bool>(), FirstTextContent(node));
        Assert.Contains("trusted", FirstTextContent(node), StringComparison.OrdinalIgnoreCase);
    }
}
