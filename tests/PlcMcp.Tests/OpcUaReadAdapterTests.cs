using System.Net;
using System.Net.Sockets;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using Opc.Ua.Server;
using PlcMcp.Adapters;
using PlcMcp.Adapters.Protocols;
using PlcMcp.Contracts.Models;

namespace PlcMcp.Tests;

/// <summary>
/// Contract coverage for the read-only OPC UA adapter: endpoint/NodeId validation, batch
/// limits and the permanent write refusal. Nothing here opens a socket.
/// </summary>
/// <summary>
/// Shares the OPC UA collection with the loopback class because the PKI root is process wide.
/// </summary>
[Collection(OpcUaLoopbackFixture.Name)]
public sealed class OpcUaReadAdapterContractTests
{
    private static TargetProfile Target(
        int port = 4840,
        int timeout = 2000,
        string? endpointUrl = null,
        bool useSecurity = true,
        bool simulation = false) =>
        new("opcua-fixture", PlcVendor.Beckhoff, "fixture", null, null,
            new("127.0.0.1", port, TransportKind.OpcUa, TimeoutMs: timeout,
                EndpointUrl: endpointUrl, OpcUaUseSecurity: useSecurity),
            [TransportKind.OpcUa], null, new([]), "physical-readonly", simulation);

    private static TagDefinition Tag(string name, string nodeId, PlcDataType type, bool canRead = true) =>
        new(name, nodeId, type, CanRead: canRead);

    private static Uri Resolve(int port, string? url) =>
        OpcUaReadAdapter.ResolveEndpointUrl(new("127.0.0.1", port, TransportKind.OpcUa, EndpointUrl: url));

    [Theory]
    [InlineData("opc.tcp://10.0.0.9:4840/UA/Server", "10.0.0.9", 4840, "/UA/Server")]
    [InlineData("OPC.TCP://plc.example:4841", "plc.example", 4841, "/")]
    [InlineData("opc.tcp://gateway.local", "gateway.local", 4840, "/")]
    public void EndpointUrl_AcceptsAbsoluteOpcTcpUrisAndKeepsPathAndPort(string url, string host, int port, string path)
    {
        var uri = Resolve(port, url);
        Assert.Equal("opc.tcp", uri.Scheme);
        Assert.Equal(host, uri.Host);
        Assert.Equal(port, uri.Port);
        Assert.Equal(path, uri.AbsolutePath);
    }

    [Fact]
    public void EndpointUrl_KeepsExplicitPortOverProfilePort()
    {
        var uri = Resolve(5000, "opc.tcp://gateway.local:4841/plc/everywhere");
        Assert.Equal(4841, uri.Port);
        Assert.Equal("/plc/everywhere", uri.AbsolutePath);
    }

    [Fact]
    public void EndpointUrl_BuildsHostAndPortWhenAbsent() =>
        Assert.Equal(new Uri("opc.tcp://127.0.0.1:4841"), Resolve(4841, null));

    [Theory]
    [InlineData("http://127.0.0.1:4840")]
    [InlineData("opc.tcp://user:pass@127.0.0.1:4840")]
    [InlineData("opc.tcp://127.0.0.1:4840?chan=1")]
    [InlineData("opc.tcp://127.0.0.1:4840#frag")]
    [InlineData("127.0.0.1:4840")]
    public void EndpointUrl_RejectsMalformedOrCredentialBearingUris(string url) =>
        Assert.Throws<ArgumentException>(() => Resolve(4840, url));

    [Theory]
    [InlineData("ns=2;i=1001", 2, 1001u)]
    [InlineData("ns=7;i=5", 7, 5u)]
    [InlineData("i=2258", 0, 2258u)]
    public void ParseNodeId_AcceptsNumericIdentifiers(string text, byte index, uint id)
    {
        var nodeId = OpcUaReadAdapter.ParseNodeId(Tag("t", text, PlcDataType.Int32));
        Assert.Equal((ushort)index, nodeId.NamespaceIndex);
        Assert.Equal(id, nodeId.Identifier);
    }

    [Theory]
    [InlineData("ns=3;s=Temperature")]
    [InlineData("ns=1;g=0f2b1c4e-6d3a-4a52-9d2f-3d1e0a7b8c9d")]
    [InlineData("ns=2;b=AQID")]
    public void ParseNodeId_AcceptsStringGuidAndBinaryIdentifiers(string text)
    {
        var nodeId = OpcUaReadAdapter.ParseNodeId(Tag("t", text, PlcDataType.Real));
        Assert.False(NodeId.IsNull(nodeId));
        Assert.Equal(text.ToLowerInvariant(), nodeId.ToString().ToLowerInvariant());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-node-id")]
    [InlineData("ns=2;i=-5")]
    [InlineData("ns=x;i=1")]
    [InlineData("ns=2;q=Temperature")]
    public void ParseNodeId_RejectsInvalidNativeAddress(string text) =>
        Assert.Throws<ArgumentException>(() => OpcUaReadAdapter.ParseNodeId(Tag("t", text, PlcDataType.Int32)));

    [Fact]
    public void Adapter_NeverAdvertisesWrites()
    {
        var adapter = new OpcUaReadAdapter();
        Assert.Equal("opcua-readonly", adapter.AdapterId);
        Assert.Equal([TransportKind.OpcUa], adapter.Transports);
        Assert.Equal(PlcVendor.Generic, adapter.Vendor);
        Assert.False(adapter.CanWrite(Target()));
        Assert.Equal(CapabilityStatus.Unsupported, adapter.Capabilities.Single(x => x.Name == "write_tags").Status);
        Assert.Equal(CapabilityStatus.Unsupported, adapter.Capabilities.Single(x => x.Name == "compile").Status);
        Assert.Equal(CapabilityStatus.Unsupported, adapter.Capabilities.Single(x => x.Name == "download").Status);
        Assert.Equal(CapabilityStatus.Experimental, adapter.Capabilities.Single(x => x.Name == "read_tags").Status);
        Assert.Equal(CapabilityStatus.Supported, adapter.Capabilities.Single(x => x.Name == "browse_symbols").Status);
        Assert.Equal(CapabilityStatus.Experimental, adapter.Capabilities.Single(x => x.Name == "browse_address_space").Status);
    }

    [Fact]
    public async Task WriteAsync_IsRejectedEvenWhenTheServerNodeWouldAllowIt()
    {
        var adapter = new OpcUaReadAdapter();
        var tag = Tag("Writable", "ns=2;i=1012", PlcDataType.Int32);
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => adapter.WriteAsync(Target(), tag, 5));
        Assert.Contains("read-only", error.Message);
        Assert.False(adapter.CanWrite(Target()));
    }

    [Fact]
    public async Task ReadAsync_RejectsEmptyAndOversizedBatchesBeforeConnecting()
    {
        var adapter = new OpcUaReadAdapter();
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.ReadAsync(Target(), []));

        var oversized = Enumerable.Range(1, OpcUaReadAdapter.MaxBatchSize + 1)
            .Select(i => Tag($"t{i}", $"ns=2;i={i}", PlcDataType.Int32)).ToArray();
        var error = await Assert.ThrowsAsync<ArgumentException>(() => adapter.ReadAsync(Target(), oversized));
        Assert.Contains("128", error.Message);
    }

    [Fact]
    public async Task ReadAsync_RejectsUnreadableTagBeforeConnecting() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => new OpcUaReadAdapter()
            .ReadAsync(Target(), [Tag("hidden", "ns=2;i=1", PlcDataType.Int32, canRead: false)]));

    [Theory]
    [InlineData("%%%", typeof(ArgumentException))]
    [InlineData("", typeof(ArgumentException))]
    public async Task ReadAsync_RejectsInvalidNodeIdBeforeConnecting(string address, Type expected) =>
        await Assert.ThrowsAsync(expected, () => new OpcUaReadAdapter()
            .ReadAsync(Target(), [Tag("bad", address, PlcDataType.Real)]));

    [Fact]
    public async Task ReadAsync_RejectsSimulationAndForeignTransport()
    {
        var adapter = new OpcUaReadAdapter();
        var tags = new[] { Tag("t", "ns=2;i=1", PlcDataType.Int32) };
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.ReadAsync(Target(simulation: true), tags));

        var modbus = new TargetProfile("wrong", PlcVendor.Generic, "fixture", null, null,
            new("127.0.0.1", 502, TransportKind.ModbusTcp), [TransportKind.ModbusTcp], null, new([]), "physical-readonly");
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.ReadAsync(modbus, tags));
    }

    [Theory]
    [InlineData(99)]
    [InlineData(30001)]
    public async Task ReadAsync_RejectsTimeoutOutsideTheSupportedBudget(int timeoutMs) =>
        await Assert.ThrowsAsync<ArgumentException>(() => new OpcUaReadAdapter()
            .ReadAsync(Target(timeout: timeoutMs), [Tag("t", "ns=2;i=1", PlcDataType.Int32)]));

    [Fact]
    public void PkiRoot_DefaultsUnderLocalApplicationDataAndHonoursAbsoluteOverride()
    {
        string original = Environment.GetEnvironmentVariable(OpcUaReadAdapter.PkiRootVariable) ?? "";
        try
        {
            Environment.SetEnvironmentVariable(OpcUaReadAdapter.PkiRootVariable, "");
            Assert.EndsWith(Path.Combine("PlcMcp", "opcua-pki"), OpcUaReadAdapter.ResolvePkiRoot());

            string temp = Path.Combine(Path.GetTempPath(), "plcmcp-pki-root");
            Environment.SetEnvironmentVariable(OpcUaReadAdapter.PkiRootVariable, temp);
            Assert.Equal(temp, OpcUaReadAdapter.ResolvePkiRoot());

            Environment.SetEnvironmentVariable(OpcUaReadAdapter.PkiRootVariable, "relative/pki");
            Assert.Throws<InvalidOperationException>(() => OpcUaReadAdapter.ResolvePkiRoot());
        }
        finally
        {
            Environment.SetEnvironmentVariable(OpcUaReadAdapter.PkiRootVariable, original);
        }
    }

    [Fact]
    public void Composition_SelectsOpcUaAdapterAndKeepsReadOnlyPolicy()
    {
        var host = ConfiguredPlcComposition.Create(new(1,
            [new("opcua", PlcVendor.Beckhoff, "CX9020",
                new("127.0.0.1", 4840, TransportKind.OpcUa, TimeoutMs: 2000,
                    EndpointUrl: "opc.tcp://127.0.0.1:4840/UA", OpcUaUseSecurity: true),
                [new("Line", "ns=4;s=Axis.Line", PlcDataType.String)])]));

        var target = host.Service.GetTarget("opcua");
        Assert.Equal(TransportKind.OpcUa, target.Endpoint.Transport);
        Assert.True(target.Endpoint.OpcUaUseSecurity);
        Assert.Equal("opcua-readonly", ConfiguredPlcComposition
            .SelectAdapter([new OpcUaReadAdapter()], TransportKind.OpcUa, PlcVendor.Beckhoff).AdapterId);
        Assert.Equal(CapabilityStatus.Unsupported, target.Capabilities.GetStatus("write_tags"));
        Assert.Equal("physical-readonly", target.PolicyId);
    }

    [Fact]
    public void Composition_RejectsInvalidOpcUaConfiguration()
    {
        // A non opc.tcp scheme is refused even though the transport says OPC UA.
        Assert.Throws<ArgumentException>(() => ConfiguredPlcComposition.Create(new(1,
            [new("bad", PlcVendor.Generic, "fixture",
                new("127.0.0.1", 4840, TransportKind.OpcUa, EndpointUrl: "http://127.0.0.1:4840"),
                [new("t", "ns=2;i=1", PlcDataType.Int32)])])));

        Assert.Throws<ArgumentException>(() => ConfiguredPlcComposition.Create(new(1,
            [new("bad", PlcVendor.Generic, "fixture",
                new("127.0.0.1", 4840, TransportKind.OpcUa),
                [new("t", "not a node id", PlcDataType.Int32)])])));

        // endpointUrl stays an OPC UA only escape hatch.
        Assert.Throws<ArgumentException>(() => ConfiguredPlcComposition.Create(new(1,
            [new("bad", PlcVendor.Generic, "fixture",
                new("127.0.0.1", 502, TransportKind.ModbusTcp, EndpointUrl: "opc.tcp://127.0.0.1:4840"),
                [new("t", "HR100", PlcDataType.Int16)])])));
    }

    [Fact]
    public void VendorAndTransportEnumerationsCoverThePlannedProfiles()
    {
        // Presence guard rather than whole-enum equality: other agents may legitimately add
        // vendors for new adapters, but none of the profile vendors may disappear or rename.
        var vendors = Enum.GetValues<PlcVendor>();
        foreach (var vendor in new[] {
                PlcVendor.Siemens, PlcVendor.Omron, PlcVendor.Mitsubishi, PlcVendor.Inovance, PlcVendor.Keyence,
                PlcVendor.Generic, PlcVendor.Codesys, PlcVendor.Rockwell, PlcVendor.Beckhoff, PlcVendor.Schneider,
                PlcVendor.Delta, PlcVendor.Panasonic, PlcVendor.Wago })
            Assert.Contains(vendor, vendors);
        Assert.Equal(vendors.Length, vendors.Select(v => v.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        foreach (var transport in new[] { TransportKind.OpcUa, TransportKind.EtherNetIp, TransportKind.Ads, TransportKind.MewtocolTcp })
            Assert.Contains(transport, Enum.GetValues<TransportKind>());

        // EtherNet-IP, ADS and Mewtocol still have no read adapter, so selection must fail loudly.
        Assert.Throws<NotSupportedException>(() => ConfiguredPlcComposition
            .SelectAdapter([new OpcUaReadAdapter()], TransportKind.Ads, PlcVendor.Beckhoff));
        Assert.Throws<NotSupportedException>(() => ConfiguredPlcComposition
            .SelectAdapter([new OpcUaReadAdapter()], TransportKind.MewtocolTcp, PlcVendor.Panasonic));
        Assert.Throws<NotSupportedException>(() => ConfiguredPlcComposition
            .SelectAdapter([new OpcUaReadAdapter()], TransportKind.EtherNetIp, PlcVendor.Rockwell));
    }

    [Fact]
    public void EndpointProfile_KeepsOpcUaFieldsOptional()
    {
        var plain = new EndpointProfile("10.0.0.5", 502, TransportKind.ModbusTcp);
        Assert.Null(plain.EndpointUrl);
        Assert.True(plain.OpcUaUseSecurity);
        Assert.Equal(3000, plain.TimeoutMs);
    }

    [Fact]
    public void Browse_DefaultAndHardBudgetsAreBounded()
    {
        Assert.Equal(1, OpcUaReadAdapter.DefaultBrowseDepth);
        Assert.Equal(100, OpcUaReadAdapter.DefaultBrowseMaxNodes);
        Assert.Equal(4, OpcUaReadAdapter.MaxBrowseDepth);
        Assert.Equal(500, OpcUaReadAdapter.MaxBrowseMaxNodes);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(5, 100)]
    [InlineData(1, 0)]
    [InlineData(1, 501)]
    public async Task Browse_RejectsOutOfRangeBudgetsBeforeConnecting(int depth, int maxNodes) =>
        await Assert.ThrowsAsync<ArgumentException>(() => new OpcUaReadAdapter()
            .BrowseAsync(Target(), null, depth, maxNodes));

    [Fact]
    public void ResolveBrowseNodeId_UsesNamespaceIndexWhenThereIsNoUri()
    {
        var table = new NamespaceTable();
        var expanded = new ExpandedNodeId(77u, 1);
        var nodeId = OpcUaReadAdapter.ResolveBrowseNodeId(expanded, table);

        Assert.Equal(1, nodeId.NamespaceIndex);
        Assert.Equal(77u, nodeId.Identifier);
    }

    [Fact]
    public void ResolveBrowseNodeId_ResolvesNamespaceUriThroughTheSessionTable()
    {
        const string remoteNamespace = "urn:remote-server:plc";
        var table = new NamespaceTable();
        int expectedIndex = table.GetIndexOrAppend(remoteNamespace);
        Assert.True(expectedIndex > 0, "the remote namespace must not collide with the local default");

        // NamespaceIndex is 0 (a remote namespace), so only the URI can place it correctly.
        var expanded = new ExpandedNodeId(42u, remoteNamespace, 0);
        var nodeId = OpcUaReadAdapter.ResolveBrowseNodeId(expanded, table);

        Assert.Equal((ushort)expectedIndex, nodeId.NamespaceIndex);
        Assert.Equal(42u, nodeId.Identifier);
        Assert.NotEqual((ushort)0, nodeId.NamespaceIndex);
    }

    [Fact]
    public void ResolveBrowseNodeId_ReturnsNullForNullOrUnknownUri()
    {
        Assert.True(NodeId.IsNull(OpcUaReadAdapter.ResolveBrowseNodeId(null!, new NamespaceTable())));

        // A URI with no usable table cannot be mapped, so it degrades to Null rather than ns=0.
        var withoutTable = new ExpandedNodeId(9u, "urn:unmapped", 0);
        Assert.True(NodeId.IsNull(OpcUaReadAdapter.ResolveBrowseNodeId(withoutTable, null!)));

        // A table that does not contain the URI also yields Null (ExpandedNodeId.ToNodeId -> null).
        var unknown = new ExpandedNodeId(11u, "urn:not-in-table", 0);
        Assert.True(NodeId.IsNull(OpcUaReadAdapter.ResolveBrowseNodeId(unknown, new NamespaceTable())));
    }

    [Fact]
    public void ResolveBrowseNodeId_RejectsRemoteServerIndex()
    {
        // "svr=" is the ExpandedNodeId text form for a non-zero ServerIndex (a node on another
        // server), which cannot be represented as a local NodeId.
        var remote = ExpandedNodeId.Parse("svr=3;ns=0;i=7");
        Assert.Equal(3u, remote.ServerIndex);
        Assert.True(NodeId.IsNull(OpcUaReadAdapter.ResolveBrowseNodeId(remote, new NamespaceTable())));
    }
}

/// <summary>
/// Loopback coverage against an in-process opc.tcp server from the same SDK release:
/// signed and encrypted anonymous endpoint, batch reads, per-item bad statuses,
/// unknown NodeIds, the 128-point limit, timeout/cancellation and the default write refusal.
/// </summary>
[Collection(OpcUaLoopbackFixture.Name)]
public sealed class OpcUaReadAdapterLoopbackTests(OpcUaLoopbackFixture fx)
{
    private TargetProfile Target(bool trustServerCertificate, int? port = null, int timeout = 20000)
    {
        Environment.SetEnvironmentVariable(OpcUaReadAdapter.PkiRootVariable,
            trustServerCertificate ? fx.TrustedClientRoot : fx.UntrustedClientRoot);
        int resolved = port ?? fx.Port;
        return new("opcua-loopback", PlcVendor.Beckhoff, "fixture", null, null,
            new("127.0.0.1", resolved, TransportKind.OpcUa, TimeoutMs: timeout,
                EndpointUrl: $"opc.tcp://127.0.0.1:{resolved}", OpcUaUseSecurity: true),
            [TransportKind.OpcUa], null, new([]), "physical-readonly");
    }

    private TagDefinition Tag(string name, uint id, PlcDataType type) =>
        new(name, $"ns={fx.NamespaceIndex};i={id}", type);

    [Fact]
    public async Task BatchRead_MapsValuesTypesAndSourceTimestamps()
    {
        var before = DateTime.UtcNow.AddSeconds(-30);
        var values = await new OpcUaReadAdapter().ReadAsync(Target(trustServerCertificate: true),
        [
            Tag("pressure", OpcUaLoopbackFixture.NodeInt32, PlcDataType.Int32),
            Tag("temperature", OpcUaLoopbackFixture.NodeDouble, PlcDataType.Double),
            Tag("mode", OpcUaLoopbackFixture.NodeString, PlcDataType.String),
            Tag("running", OpcUaLoopbackFixture.NodeBool, PlcDataType.Bool),
            Tag("count", OpcUaLoopbackFixture.NodeUInt16, PlcDataType.UInt16),
            Tag("faults", OpcUaLoopbackFixture.NodeInt16, PlcDataType.Int16),
            Tag("rate", OpcUaLoopbackFixture.NodeReal, PlcDataType.Real)
        ]);

        Assert.Equal(7, values.Count);
        Assert.All(values, v => Assert.Equal(QualityCode.Good, v.Quality));
        Assert.Equal(1234, Assert.IsType<int>(values[0].Value));
        Assert.Equal(23.5, Assert.IsType<double>(values[1].Value));
        Assert.Equal("auto", Assert.IsType<string>(values[2].Value));
        Assert.True(Assert.IsType<bool>(values[3].Value));
        Assert.Equal((ushort)65000, Assert.IsType<ushort>(values[4].Value));
        Assert.Equal((short)-5, Assert.IsType<short>(values[5].Value));
        Assert.Equal(1.25f, Assert.IsType<float>(values[6].Value));
        Assert.All(values, v => Assert.StartsWith($"ns={fx.NamespaceIndex};i=", v.NativeAddress, StringComparison.Ordinal));
        Assert.All(values, v => Assert.Null(v.Error));
        Assert.All(values, v => Assert.InRange(v.Timestamp.UtcDateTime, before, DateTime.UtcNow.AddSeconds(5)));
    }

    [Fact]
    public async Task BatchRead_ReportsPerItemStatusWithoutLosingTheBatch()
    {
        var values = await new OpcUaReadAdapter().ReadAsync(Target(trustServerCertificate: true),
        [
            Tag("good", OpcUaLoopbackFixture.NodeInt32, PlcDataType.Int32),
            Tag("bad", OpcUaLoopbackFixture.NodeBad, PlcDataType.Int32),
            Tag("uncertain", OpcUaLoopbackFixture.NodeUncertain, PlcDataType.Int32),
            Tag("notReadable", OpcUaLoopbackFixture.NodeNotReadable, PlcDataType.Int32),
            new TagDefinition("ghost", $"ns={fx.NamespaceIndex};i=987654", PlcDataType.Int32)
        ]);

        Assert.Equal(QualityCode.Good, values[0].Quality);
        Assert.Equal(1234, Assert.IsType<int>(values[0].Value));

        Assert.Equal(QualityCode.Bad, values[1].Quality);
        Assert.Null(values[1].Value);
        Assert.Contains(nameof(StatusCodes.BadWaitingForInitialData), values[1].Error);

        Assert.Equal(QualityCode.Uncertain, values[2].Quality);
        Assert.Equal(77, Assert.IsType<int>(values[2].Value));

        Assert.Equal(QualityCode.Bad, values[3].Quality);
        Assert.Null(values[3].Value);

        Assert.Equal(QualityCode.Bad, values[4].Quality);
        Assert.Null(values[4].Value);
        Assert.Contains(nameof(StatusCodes.BadNodeIdUnknown), values[4].Error);
    }

    [Fact]
    public async Task BatchRead_ReportsTypeMismatchAsBadItem()
    {
        var values = await new OpcUaReadAdapter().ReadAsync(Target(trustServerCertificate: true),
        [
            Tag("textAsInt", OpcUaLoopbackFixture.NodeString, PlcDataType.Int32),
            Tag("text", OpcUaLoopbackFixture.NodeString, PlcDataType.String)
        ]);

        Assert.Equal(QualityCode.Bad, values[0].Quality);
        Assert.Null(values[0].Value);
        Assert.Contains("incompatible", values[0].Error);
        Assert.Equal(QualityCode.Good, values[1].Quality);
        Assert.Equal("auto", values[1].Value);
    }

    [Fact]
    public async Task BatchRead_ServesTheMaximumBatchThroughOneSession()
    {
        var tags = Enumerable.Range(0, OpcUaReadAdapter.MaxBatchSize)
            .Select(i => Tag($"pressure{i}", OpcUaLoopbackFixture.NodeInt32, PlcDataType.Int32))
            .ToArray();
        var values = await new OpcUaReadAdapter().ReadAsync(Target(trustServerCertificate: true), tags);

        Assert.Equal(OpcUaReadAdapter.MaxBatchSize, values.Count);
        Assert.All(values, v =>
        {
            Assert.Equal(QualityCode.Good, v.Quality);
            Assert.Equal(1234, v.Value);
        });
    }

    [Fact]
    public async Task Probe_ConnectsWithAnonymousIdentityAndDoesNotClaimRunState()
    {
        var result = await new OpcUaReadAdapter().ProbeAsync(Target(trustServerCertificate: true));
        Assert.True(result.Reachable, $"probe returned {result.State}: {result.Message}");
        Assert.False(result.IsSimulation);
        Assert.Equal("OPCUA_SESSION_CONNECTED", result.State);
        Assert.Contains("run state is not inferred", result.Message);
    }

    [Fact]
    public async Task SecureEndpoint_UntrustedServerCertificateIsRejected()
    {
        var adapter = new OpcUaReadAdapter();
        var tag = Tag("pressure", OpcUaLoopbackFixture.NodeInt32, PlcDataType.Int32);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            adapter.ReadAsync(Target(trustServerCertificate: false), [tag]));
        Assert.Contains("not trusted", error.Message);

        var probe = await adapter.ProbeAsync(Target(trustServerCertificate: false));
        Assert.False(probe.Reachable);
        Assert.Equal("OPCUA_CERTIFICATE_UNTRUSTED", probe.State);
    }

    [Fact]
    public async Task Read_HonoursCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new OpcUaReadAdapter()
            .ReadAsync(Target(trustServerCertificate: true),
                [Tag("pressure", OpcUaLoopbackFixture.NodeInt32, PlcDataType.Int32)], cts.Token));
    }

    [Fact]
    public async Task Read_ReportsTimeoutWhenTheServerNeverAnswers()
    {
        // A socket that accepts and stays silent: the configured budget must surface as a timeout.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var silence = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var held = new List<TcpClient>();
        var pump = Task.Run(async () =>
        {
            while (!silence.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(silence.Token);
                held.Add(client);
            }
        });

        try
        {
            var target = new TargetProfile("silent", PlcVendor.Beckhoff, "fixture", null, null,
                new("127.0.0.1", port, TransportKind.OpcUa, TimeoutMs: 200,
                    EndpointUrl: $"opc.tcp://127.0.0.1:{port}", OpcUaUseSecurity: true),
                [TransportKind.OpcUa], null, new([]), "physical-readonly");
            Environment.SetEnvironmentVariable(OpcUaReadAdapter.PkiRootVariable, fx.TrustedClientRoot);
            await Assert.ThrowsAsync<TimeoutException>(() => new OpcUaReadAdapter()
                .ReadAsync(target, [new TagDefinition("pressure", "ns=2;i=1", PlcDataType.Int32)]));
        }
        finally
        {
            silence.Cancel();
            listener.Stop();
            foreach (var client in held) client.Dispose();
            try { await pump; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task Probe_ReportsFailureInsteadOfThrowingWhenUnreachable()
    {
        int port = OpcUaLoopbackFixture.FreeTcpPort();
        var result = await new OpcUaReadAdapter().ProbeAsync(Target(trustServerCertificate: true, port: port, timeout: 5000));
        Assert.False(result.Reachable);
        Assert.Equal("OPCUA_SESSION_FAILED", result.State);
    }

    private NodeId Node(uint id) => new(id, (ushort)fx.NamespaceIndex);

    private string Canonical(uint id) => $"ns={fx.NamespaceIndex};i={id}";

    [Fact]
    public async Task Browse_DefaultRootIsObjectsFolderAndShowsTopLevelObjects()
    {
        // No explicit start node: the default is ObjectsFolder (i=85). The linked BrowseRoot folder
        // must therefore surface as a depth-1 child with a canonical parent string, and depth 1
        // never expands past one level.
        var result = await new OpcUaReadAdapter().BrowseAsync(Target(trustServerCertificate: true), depth: 1, maxNodes: 500);

        var root = Assert.Single(result.Nodes.Where(n => n.NodeId == Canonical(2000)));
        Assert.Equal(Canonical(2000), root.NodeId);
        Assert.Equal("ns=0;i=85", root.Parent); // default root is ObjectsFolder
        Assert.Equal("BrowseRoot", root.BrowseName);
        Assert.Equal((int)fx.NamespaceIndex, root.BrowseNameNamespaceIndex);
        Assert.Equal(1, root.Depth);
        Assert.Equal(NodeClass.Object, root.NodeClass);
        Assert.Null(root.DataType);
        Assert.All(result.Nodes, n => Assert.Equal(1, n.Depth));
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task Browse_DepthBudgetLimitsTraversal()
    {
        var adapter = new OpcUaReadAdapter();
        var start = Node(2000);
        var d1 = await adapter.BrowseAsync(Target(true), start, depth: 1, maxNodes: 500);
        var d2 = await adapter.BrowseAsync(Target(true), start, depth: 2, maxNodes: 500);
        var d3 = await adapter.BrowseAsync(Target(true), start, depth: 3, maxNodes: 500);

        Assert.Equal(4, d1.Nodes.Count); // F1, v1, v2, v3
        Assert.Equal(6, d2.Nodes.Count); // + F2, vMid
        Assert.Equal(8, d3.Nodes.Count); // + vDeep, vStr
        Assert.All(d1.Nodes, n => Assert.Equal(1, n.Depth));
        Assert.Equal(2, d2.Nodes.Max(n => n.Depth));
        Assert.Equal(3, d3.Nodes.Max(n => n.Depth));
        Assert.All(new[] { d1, d2, d3 }, r => Assert.False(r.Truncated));
    }

    [Fact]
    public async Task Browse_NodeBudgetTruncatesAndFlags()
    {
        var result = await new OpcUaReadAdapter().BrowseAsync(Target(true), Node(2000), depth: 4, maxNodes: 2);
        Assert.True(result.Truncated);
        Assert.Equal(2, result.Nodes.Count);
    }

    [Fact]
    public async Task Browse_PerRequestPageIsCappedToRemainingBudget()
    {
        // maxNodes 1: the first Browse against BrowseRoot is requested with maxReferencesPerNode=1,
        // so the server cannot hand back all four children; the walk returns one row and truncates.
        var result = await new OpcUaReadAdapter().BrowseAsync(Target(true), Node(2000), depth: 4, maxNodes: 1);
        Assert.True(result.Truncated);
        Assert.Single(result.Nodes);
    }

    [Fact]
    public async Task Browse_BudgetBlockingQueuedExpansionFlagsOwnerAndTruncates()
    {
        // Four children exactly fill maxNodes, so the queued child F1 cannot be expanded: the walk
        // must flag F1 itself as truncated and mark the whole result truncated.
        var result = await new OpcUaReadAdapter().BrowseAsync(Target(true), Node(2000), depth: 2, maxNodes: 4);
        Assert.True(result.Truncated);
        Assert.Equal(4, result.Nodes.Count);
        Assert.True(result.Nodes.Single(n => n.NodeId == Canonical(2001)).Truncated);
    }

    [Fact]
    public async Task Browse_ReportsVariableDataTypeAndFolderHasNone()
    {
        var result = await new OpcUaReadAdapter().BrowseAsync(Target(true), Node(2000), depth: 2, maxNodes: 500);

        var v1 = result.Nodes.Single(n => n.NodeId == Canonical(1032));
        Assert.Equal(NodeClass.Variable, v1.NodeClass);
        Assert.Equal("Int32", v1.DataType);
        Assert.Equal(Canonical(2000), v1.Parent);

        var v2 = result.Nodes.Single(n => n.NodeId == Canonical(1033));
        Assert.Equal("UInt16", v2.DataType);

        var folder = result.Nodes.Single(n => n.NodeId == Canonical(2001));
        Assert.Equal(NodeClass.Object, folder.NodeClass);
        Assert.Null(folder.DataType);
    }

    [Fact]
    public async Task Browse_CustomNamespaceZeroDataTypeUsesCanonicalNsPrefix()
    {
        // TypeFolder holds one Variable typed with a non-builtin namespace-0 DataType (i=999).
        var result = await new OpcUaReadAdapter().BrowseAsync(Target(true), Node(2003), depth: 1, maxNodes: 10);
        var variable = Assert.Single(result.Nodes);
        Assert.Equal(NodeClass.Variable, variable.NodeClass);
        Assert.Equal("ns=0;i=999", variable.DataType);
    }

    [Fact]
    public async Task Browse_DataTypeReadIsShardedAcrossMoreThanOneBatch()
    {
        // WideFolder has MaxBatchSize+2 variables, so the DataType read must shard into more than one
        // request yet still resolve every row's type without dropping structure.
        var expected = OpcUaReadAdapter.MaxBatchSize + 2;
        var result = await new OpcUaReadAdapter().BrowseAsync(Target(true), Node(2004), depth: 1, maxNodes: 500);

        Assert.Equal(expected, result.Nodes.Count);
        Assert.False(result.Truncated);
        Assert.All(result.Nodes, n => Assert.Equal("Int32", n.DataType));
        Assert.All(result.Nodes, n => Assert.Equal(NodeClass.Variable, n.NodeClass));
    }

    [Fact]
    public async Task Browse_UnknownNodeIsRejected()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new OpcUaReadAdapter()
            .BrowseAsync(Target(true), new NodeId(987654u, (ushort)fx.NamespaceIndex), depth: 1));
        Assert.Contains("browse failed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Browse_UntrustedServerCertificateIsRejected()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new OpcUaReadAdapter()
            .BrowseAsync(Target(trustServerCertificate: false), Node(2000), depth: 1));
        Assert.Contains("not trusted", ex.Message);
    }

    [Fact]
    public async Task Browse_HonoursCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new OpcUaReadAdapter()
            .BrowseAsync(Target(true), Node(2000), 1, 100, cts.Token));
    }
}

/// <summary>Shared in-process opc.tcp server on loopback with a SignAndEncrypt anonymous endpoint.</summary>
public sealed class OpcUaLoopbackFixture : IAsyncLifetime
{
    public const string Name = "opcua-loopback";
    public const string Namespace = "urn:plcmcp:opcua-loopback";

    public const uint NodeInt32 = 1001;
    public const uint NodeDouble = 1002;
    public const uint NodeString = 1003;
    public const uint NodeBool = 1004;
    public const uint NodeUInt16 = 1005;
    public const uint NodeInt16 = 1006;
    public const uint NodeReal = 1007;
    public const uint NodeBad = 1010;
    public const uint NodeUncertain = 1011;
    public const uint NodeWritable = 1012;
    public const uint NodeNotReadable = 1013;

    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "plcmcp-opcua-" + Guid.NewGuid().ToString("N")[..10]);
    private ApplicationInstance? _application;
    private StandardServer? _server;
    private LoopbackNodeManager? _nodeManager;

    public int Port { get; private set; }
    public string Url => $"opc.tcp://{IPAddress.Loopback}:{Port}";
    public string TrustedClientRoot => Path.Combine(_root, "client-trusted");
    public string UntrustedClientRoot => Path.Combine(_root, "client-untrusted");
    public ushort NamespaceIndex => _nodeManager?.NamespaceIndex
        ?? throw new InvalidOperationException("The loopback server is not running.");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        foreach (var root in new[] { TrustedClientRoot, UntrustedClientRoot })
            foreach (var leaf in new[] { "own", "trusted", "issuers", "rejected" })
                Directory.CreateDirectory(Path.Combine(root, leaf));

        Port = FreeTcpPort();
        var configuration = CreateServerConfiguration();
        await configuration.ValidateAsync(ApplicationType.Server);

        _application = new ApplicationInstance(configuration, null!) { ApplicationType = ApplicationType.Server };
        if (!await _application.CheckApplicationInstanceCertificatesAsync(true))
            throw new InvalidOperationException("Could not create the loopback server certificate.");

        // The adapter trusts servers through the local trusted store only, so publish the freshly
        // created server certificate into the "trusted" client root and leave the other empty.
        // The directory PKI store keeps public certificates in a "certs" leaf.
        var trustedCerts = Path.Combine(TrustedClientRoot, "trusted", "certs");
        Directory.CreateDirectory(trustedCerts);
        foreach (var der in Directory.GetFiles(Path.Combine(_root, "server-pki", "own"), "*.der", SearchOption.AllDirectories))
            File.Copy(der, Path.Combine(trustedCerts, Path.GetFileName(der)), overwrite: true);

        _server = new StandardServer();
        var factory = new LoopbackNodeManagerFactory();
        _server.AddNodeManager(factory);
        await _application.StartAsync(_server);
        _nodeManager = factory.Created ?? throw new InvalidOperationException("The node manager was never created.");
    }

    public async Task DisposeAsync()
    {
        Environment.SetEnvironmentVariable(OpcUaReadAdapter.PkiRootVariable, null);
        try
        {
            if (_application is not null) await _application.StopAsync();
            else _server?.Dispose();
        }
        catch (Exception) { /* the server is being torn down */ }
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    public static int FreeTcpPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private ApplicationConfiguration CreateServerConfiguration()
    {
        string Store(string leaf) => Path.Combine(_root, "server-pki", leaf);
        return new ApplicationConfiguration
        {
            ApplicationName = "PlcMcp Loopback Server",
            ApplicationUri = $"urn:{IPAddress.Loopback}:PlcMcpLoopbackServer",
            ProductUri = "urn:PlcMcp:Tests",
            ApplicationType = ApplicationType.Server,
            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Store("own"),
                    SubjectName = "CN=PlcMcp Loopback Server"
                },
                TrustedPeerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Store("trusted") },
                TrustedIssuerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Store("issuers") },
                RejectedCertificateStore = new CertificateStoreIdentifier { StoreType = CertificateStoreType.Directory, StorePath = Store("rejected") },
                // Test server only: it accepts the client certificate so the client default under
                // test (reject unknown server certificates) stays untouched.
                AutoAcceptUntrustedCertificates = true,
                AddAppCertToTrustedStore = false,
                RejectSHA1SignedCertificates = true,
                MinimumCertificateKeySize = 2048
            },
            ServerConfiguration = new ServerConfiguration
            {
                BaseAddresses = { Url },
                ServerCapabilities = { "DA" },
                SecurityPolicies =
                {
                    new ServerSecurityPolicy
                    {
                        SecurityMode = MessageSecurityMode.SignAndEncrypt,
                        SecurityPolicyUri = SecurityPolicies.Basic256Sha256
                    }
                },
                UserTokenPolicies = { new UserTokenPolicy(UserTokenType.Anonymous) },
                MinSessionTimeout = 1000,
                MaxSessionTimeout = 600000,
                MaxSessionCount = 10,
                MaxSubscriptionCount = 5,
                DurableSubscriptionsEnabled = false
            },
            TransportQuotas = new TransportQuotas { OperationTimeout = 15000, MaxMessageSize = 4 * 1024 * 1024 },
            TraceConfiguration = new TraceConfiguration { TraceMasks = 0 }
        };
    }

    private sealed class LoopbackNodeManagerFactory : INodeManagerFactory
    {
        public LoopbackNodeManager? Created { get; private set; }
        public Opc.Ua.StringCollection NamespacesUris { get; } = [Namespace];
        public INodeManager Create(IServerInternal server, ApplicationConfiguration configuration) =>
            Created = new LoopbackNodeManager(server, configuration);
    }

    private sealed class LoopbackNodeManager(IServerInternal server, ApplicationConfiguration configuration)
        : CustomNodeManager2(server, configuration, Namespace)
    {
        public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            lock (Lock)
            {
                Add(NodeInt32, 1234, DataTypeIds.Int32);
                Add(NodeDouble, 23.5d, DataTypeIds.Double);
                Add(NodeString, "auto", DataTypeIds.String);
                Add(NodeBool, true, DataTypeIds.Boolean);
                Add(NodeUInt16, (ushort)65000, DataTypeIds.UInt16);
                Add(NodeInt16, (short)-5, DataTypeIds.Int16);
                Add(NodeReal, 1.25f, DataTypeIds.Float);
                Add(NodeWritable, 7, DataTypeIds.Int32, writeable: true);
                Add(NodeBad, 0, DataTypeIds.Int32, status: StatusCodes.BadWaitingForInitialData);
                Add(NodeUncertain, 77, DataTypeIds.Int32, status: StatusCodes.UncertainLastUsableValue);
                Add(NodeNotReadable, 3, DataTypeIds.Int32, readable: false);

                // Deterministic subtree for the bounded browse tests:
                // BrowseRoot(2000) -> F1(2001) -> F2(2002), plus flat leaves under BrowseRoot and F1.
                var browseRoot = AddFolder(2000, "BrowseRoot");
                var f1 = AddFolder(2001, "F1");
                var f2 = AddFolder(2002, "F2");
                var vDeep = Add(1030, 41, DataTypeIds.Int32);
                var vMid = Add(1031, 42, DataTypeIds.Int32);
                var v1 = Add(1032, 1, DataTypeIds.Int32);
                var v2 = Add(1033, (ushort)2, DataTypeIds.UInt16);
                var v3 = Add(1034, 3, DataTypeIds.Int32);
                var vStr = Add(1035, "text", DataTypeIds.String);

                LinkToObjectsFolder(externalReferences, browseRoot);
                Organizes(browseRoot, f1);
                Organizes(browseRoot, v1);
                Organizes(browseRoot, v2);
                Organizes(browseRoot, v3);
                Organizes(f1, f2);
                Organizes(f1, vMid);
                Organizes(f2, vDeep);
                Organizes(f2, vStr);

                // A folder holding a Variable whose DataType is a custom namespace-0 id, so the
                // browse DataType fallback must print the canonical "ns=0;..." form.
                var typeFolder = AddFolder(2003, "TypeFolder");
                var customType = Add(1036, 1, new NodeId(999u, 0));
                Organizes(typeFolder, customType);
                LinkToObjectsFolder(externalReferences, typeFolder);

                // A wide folder with more than MaxBatchSize Variable children exercises the sharded
                // DataType read while keeping every structural row.
                var wideFolder = AddFolder(2004, "WideFolder");
                LinkToObjectsFolder(externalReferences, wideFolder);
                for (uint i = 0; i < OpcUaReadAdapter.MaxBatchSize + 2; i++)
                    Organizes(wideFolder, Add(3000 + i, (int)i, DataTypeIds.Int32));
            }
        }

        private FolderState AddFolder(uint id, string name)
        {
            var folder = new FolderState(null!)
            {
                NodeId = new NodeId(id, NamespaceIndex),
                BrowseName = new QualifiedName(name, NamespaceIndex),
                DisplayName = new LocalizedText(name),
                Description = new LocalizedText($"loopback folder {name}"),
                TypeDefinitionId = ObjectTypeIds.FolderType,
                WriteMask = AttributeWriteMask.None,
                UserWriteMask = AttributeWriteMask.None,
                EventNotifier = EventNotifiers.None
            };
            AddPredefinedNode(SystemContext, folder);
            return folder;
        }

        private static void Organizes(NodeState parent, NodeState child)
        {
            parent.AddReference(ReferenceTypeIds.Organizes, false, child.NodeId);
            child.AddReference(ReferenceTypeIds.Organizes, true, parent.NodeId);
        }

        private static void LinkToObjectsFolder(IDictionary<NodeId, IList<IReference>> externalReferences, NodeState root)
        {
            NodeId objectsFolder = ObjectIds.ObjectsFolder;
            if (!externalReferences.TryGetValue(objectsFolder, out var references))
                externalReferences[objectsFolder] = references = new List<IReference>();
            references.Add(new NodeStateReference(ReferenceTypeIds.Organizes, false, root.NodeId));
            root.AddReference(ReferenceTypeIds.Organizes, true, objectsFolder);
        }

        private BaseDataVariableState Add(uint id, object value, NodeId dataType, bool writeable = false,
            bool readable = true, StatusCode? status = null)
        {
            byte access = 0;
            if (readable) access |= AccessLevels.CurrentRead;
            if (writeable) access |= AccessLevels.CurrentWrite;
            var node = new BaseDataVariableState(null!)
            {
                NodeId = new NodeId(id, NamespaceIndex),
                BrowseName = new QualifiedName($"tag{id}", NamespaceIndex),
                DisplayName = new LocalizedText($"tag{id}"),
                Description = new LocalizedText($"loopback tag {id}"),
                TypeDefinitionId = VariableTypes.BaseDataVariableType,
                DataType = dataType,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = access,
                UserAccessLevel = access,
                WriteMask = AttributeWriteMask.None
            };
            // Assigning Value resets the status, so the simulated quality goes on afterwards.
            node.Value = value;
            node.StatusCode = status ?? StatusCodes.Good;
            node.Timestamp = DateTime.UtcNow;
            AddPredefinedNode(SystemContext, node);
            return node;
        }
    }
}

[CollectionDefinition(OpcUaLoopbackFixture.Name)]
public sealed class OpcUaLoopbackCollection : ICollectionFixture<OpcUaLoopbackFixture>;
