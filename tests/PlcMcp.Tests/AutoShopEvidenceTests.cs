using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using PlcMcp.AutoShopNativeBridge.Crypto;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Workers.AutoShop.InjectBridge;
using PlcMcp.Server.Governance;

namespace PlcMcp.Tests;

public sealed partial class AutoShopInjectToolsTests
{
    [Fact]
    public async Task Compile_SameNameReplacement_HasFreshHashAndNoDuplicateEntry()
    {
        string dir = NewTempDir("compile-replace");
        BuildTestProjectSource(dir);
        Directory.CreateDirectory(Path.Combine(dir, "Compile"));
        string path = Path.Combine(dir, "Compile", "MAIN.compile");
        File.WriteAllBytes(path, AutoShopProjectCrypt.EncryptBlob([0x53, 0x41, 3, 0, 1, 2, 3, 4]));
        string oldHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        var mock = StartMock(reply => DropAndAccept(reply, path, [0x53, 0x41, 3, 0, 5, 6, 7, 8]));
        var tools = NewTools(pipeName: mock.PipeName, probe: _ => SuccessSnapshot(dir));
        Assert.True((await tools.OpenProjectAsync(dir)).Success);

        var report = await tools.CompileAsync();

        Assert.True(report.Success, report.Message);
        var artifact = Assert.Single(report.Artifacts, a => a.Name == "MAIN.compile");
        Assert.True(artifact.IsNew);
        Assert.Equal(Path.Combine("Compile", "MAIN.compile"), artifact.RelativePath);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), artifact.Sha256);
        Assert.NotEqual(oldHash, artifact.Sha256);
        Assert.Contains("compiler error count", report.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compile_AuxiliaryArtifactAlone_CannotEndCompileWait()
    {
        string dir = NewTempDir("compile-delayed");
        BuildTestProjectSource(dir);
        Directory.CreateDirectory(Path.Combine(dir, "Compile"));
        Task? writer = null;
        var mock = StartMock(reply =>
        {
            File.WriteAllBytes(Path.Combine(dir, "project.foid"), [1]);
            writer = Task.Run(async () =>
            {
                await Task.Delay(250); // longer than the test grace window
                File.WriteAllBytes(Path.Combine(dir, "Compile", "MAIN.compile"),
                    AutoShopProjectCrypt.EncryptBlob([0x53, 0x41, 3, 0, 1, 2, 3, 4]));
            });
            return BuildResult(reply, "{\"compile\":\"submitted\"}");
        });
        var tools = NewTools(pipeName: mock.PipeName, probe: _ => SuccessSnapshot(dir),
            compilePoll: TimeSpan.FromSeconds(2));
        await tools.OpenProjectAsync(dir);

        var report = await tools.CompileAsync();
        if (writer is not null) await writer;

        Assert.True(report.Success, report.Message);
        Assert.Contains(report.Artifacts, a => a.Name == "MAIN.compile" && a.DecryptedOk && a.IsNew);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Compile_CorruptProduct_ReportsFailureInsteadOfThrowingOrSucceeding(int kind)
    {
        string dir = NewTempDir("compile-corrupt");
        BuildTestProjectSource(dir);
        Directory.CreateDirectory(Path.Combine(dir, "Compile"));
        var mock = StartMock(reply =>
        {
            byte[] bytes = kind switch
            {
                0 => [],
                1 => [1, 2, 3],
                _ => AutoShopProjectCrypt.EncryptBlob([1, 2, 3, 4])
            };
            File.WriteAllBytes(Path.Combine(dir, "Compile", "bad.compile"), bytes);
            return BuildResult(reply, "{\"compile\":\"submitted\"}");
        });
        var tools = NewTools(pipeName: mock.PipeName, probe: _ => SuccessSnapshot(dir),
            compilePoll: TimeSpan.FromMilliseconds(300));
        await tools.OpenProjectAsync(dir);

        var report = await tools.CompileAsync();

        Assert.False(report.Success);
        Assert.True(report.PollTimedOut);
        var bad = Assert.Single(report.Artifacts, a => a.Name == "bad.compile");
        Assert.False(bad.DecryptedOk);
        Assert.NotNull(bad.DecryptError);
        Assert.Equal(64, bad.Sha256?.Length);
    }

    [Fact]
    public async Task Compile_AcceptedRequestWithoutUpdatedProduct_IsNotSuccess()
    {
        string dir = NewTempDir("compile-noop");
        BuildTestProjectSource(dir);
        Directory.CreateDirectory(Path.Combine(dir, "Compile"));
        File.WriteAllBytes(Path.Combine(dir, "Compile", "old.compile"), AutoShopProjectCrypt.EncryptBlob([0x53, 0x41, 3, 0, 1, 2, 3, 4]));
        var mock = StartMock(reply => BuildResult(reply, "{\"compile\":\"submitted\"}"));
        var tools = NewTools(pipeName: mock.PipeName, probe: _ => SuccessSnapshot(dir),
            compilePoll: TimeSpan.FromMilliseconds(300));
        await tools.OpenProjectAsync(dir);

        var report = await tools.CompileAsync();

        Assert.False(report.Success);
        Assert.True(report.PollTimedOut);
        Assert.DoesNotContain(report.Artifacts, a => a.IsNew);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task MonitorRead_IncompleteOrInvalidDeliveryCount_IsNotReadSuccess(int delivered)
    {
        string dir = NewTempDir("monitor-partial");
        BuildTestProjectSource(dir);
        var mock = StartMock(reply => reply.Method switch
        {
            "set_target" => BuildResult(reply, "{\"stored\":true}"),
            "read_status" => BuildResult(reply, "{\"execModeCallResult\":0,\"gcmStateCallResult\":0}"),
            "read_elements" => BuildResult(reply, $"{{\"count\":2,\"delivered\":{delivered},\"values\":\"D100=4660;M0=1\"}}"),
            _ => BuildError(reply, -32601, "unknown")
        });
        var tools = NewTools(pipeName: mock.PipeName, probe: _ => SuccessSnapshot(dir));
        await tools.OpenProjectAsync(dir);

        var report = await tools.MonitorReadAsync("D100,M0");

        Assert.True(report.CallReceiptSucceeded);
        Assert.False(report.Success);
        Assert.Equal(delivered, report.Delivered);
        Assert.Equal("vendor", report.Source);
        Assert.Null(report.Values);
    }

    [Theory]
    [InlineData("D100,M0")]
    [InlineData("HR100,DI0")]
    public async Task MonitorRead_ModbusSource_ReadsTypedValuesWithoutOwnedIde(string addresses)
    {
        await using var server = new MonitorModbusServer(2);
        var tools = new AutoShopInjectTools(NewTempDir("modbus-monitor"),
            new AutoShopInjectToolsOptions { SimulatorModbusPort = server.Port });

        var report = await tools.MonitorReadAsync(addresses, "modbus");
        await server.Completion;

        Assert.True(report.Success, report.Message);
        Assert.Equal("modbus", report.Source);
        Assert.Null(report.HostPid);
        Assert.Equal(2, report.Delivered);
        Assert.NotNull(report.Values);
        Assert.Equal((ushort)0x1234, Assert.IsType<ushort>(report.Values[0].Value));
        Assert.IsType<bool>(report.Values[1].Value);
        Assert.All(report.Values, v => { Assert.Equal(QualityCode.Good, v.Quality); Assert.Null(v.Error); Assert.NotEqual(default, v.Timestamp); });
        Assert.False(report.ElementReceiptSucceeded); // no vendor DLL receipt was fabricated
        Assert.Contains("Not vendor-DLL", report.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task MonitorRead_ModbusSource_InvalidProtocolReply_NeverReturnsGoodData(bool wrongTransaction, bool exception)
    {
        await using var server = new MonitorModbusServer(1, wrongTransaction, exception);
        var tools = new AutoShopInjectTools(NewTempDir("modbus-error"),
            new AutoShopInjectToolsOptions { SimulatorModbusPort = server.Port });

        var report = await tools.MonitorReadAsync("D100", "modbus");
        await server.Completion;

        Assert.False(report.Success);
        Assert.Equal(0, report.Delivered);
        Assert.NotNull(report.Values);
        Assert.All(report.Values, v => { Assert.NotEqual(QualityCode.Good, v.Quality); Assert.Null(v.Value); Assert.NotNull(v.Error); });
    }

    [Theory]
    [InlineData("")]
    [InlineData("D100,")]
    [InlineData("D100,d100")]
    [InlineData("D-1")]
    [InlineData("DD100")]
    [InlineData("X8")]
    [InlineData("D99999")]
    public async Task MonitorRead_ModbusSource_InvalidAddresses_AreRejectedBeforeConnection(string addresses)
    {
        var tools = NewTools();
        await Assert.ThrowsAsync<ArgumentException>(() => tools.MonitorReadAsync(addresses, "modbus"));
    }

    [Fact]
    public async Task MonitorRead_ModbusSource_RejectsLargeBatchAndUnknownSource()
    {
        var tools = NewTools();
        await Assert.ThrowsAsync<ArgumentException>(() => tools.MonitorReadAsync(string.Join(',', Enumerable.Range(0, 33).Select(i => "D" + i)), "modbus"));
        await Assert.ThrowsAsync<ArgumentException>(() => tools.MonitorReadAsync("D100", "unknown"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.MonitorReadAsync("D100", "modbus", cts.Token));
    }

    private sealed class MonitorModbusServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(8));
        internal int Port { get; }
        internal Task Completion { get; }
        internal MonitorModbusServer(int count, bool wrongTransaction = false, bool exception = false)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Completion = Task.Run(async () =>
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var stream = client.GetStream();
                for (int i = 0; i < count; i++)
                {
                    byte[] request = new byte[12];
                    await stream.ReadExactlyAsync(request, _stop.Token);
                    Assert.Contains(request[7], new byte[] { 1, 2, 3, 4 }); // read functions only
                    byte[] payload = exception ? [(byte)(request[7] | 0x80), 2]
                        : request[7] < 3 ? [request[7], 1, 0] : [request[7], 2, 0x12, 0x34];
                    byte[] response = new byte[7 + payload.Length];
                    request.AsSpan(0, 7).CopyTo(response);
                    if (wrongTransaction) response[1]++;
                    BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(4), (ushort)(1 + payload.Length));
                    payload.CopyTo(response, 7);
                    await stream.WriteAsync(response, _stop.Token);
                }
            });
        }
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await Completion; }
            catch (OperationCanceledException) { }
            catch (SocketException) when (_stop.IsCancellationRequested) { }
            _stop.Dispose();
        }
    }
}
