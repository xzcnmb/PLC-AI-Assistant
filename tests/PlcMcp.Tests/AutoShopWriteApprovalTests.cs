using PlcMcp.Contracts.Models;
using PlcMcp.Runtime.Governance;
using PlcMcp.Server.Governance;

namespace PlcMcp.Tests;

public sealed class AutoShopWriteApprovalTests
{
    private static TargetProfile PhysicalTarget(string host = "192.0.2.20") =>
        new("inovance-test", PlcVendor.Inovance, "H5U", null, null,
            new(host, 502, TransportKind.ModbusTcp, Unit: 1),
            [TransportKind.ModbusTcp], null, new([]), "physical-readonly");

    [Fact]
    public async Task PhysicalLoopbackTarget_StillRequiresApproval()
    {
        int transportCalls = 0;
        var service = new AutoShopWriteRegisterService(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".log"),
            new AutoShopWriteRegisterOptions
            {
                TransportFactory = (_, _) =>
                {
                    transportCalls++;
                    return Task.FromResult<Stream>(new MemoryStream());
                }
            });

        var report = await service.WriteAsync(PhysicalTarget("127.0.0.1"), "D100", 1234,
            allowPhysicalWrite: true);

        Assert.False(report.Success);
        Assert.Contains("approvalBinding", report.Message, StringComparison.Ordinal);
        Assert.Equal(0, transportCalls);
    }

    [Fact]
    public void OperationDigest_BindsMappedModbusOperationAndNormalizesAddress()
    {
        var target = PhysicalTarget();

        Assert.Equal(
            AutoShopWriteRegisterService.ComputeOperationDigest(target, "D100", 1234),
            AutoShopWriteRegisterService.ComputeOperationDigest(target, "d100", 1234));
        Assert.NotEqual(
            AutoShopWriteRegisterService.ComputeOperationDigest(target, "D100", 1234),
            AutoShopWriteRegisterService.ComputeOperationDigest(target, "D100", 1235));
        Assert.NotEqual(
            AutoShopWriteRegisterService.ComputeOperationDigest(target, "D100", 1234),
            AutoShopWriteRegisterService.ComputeOperationDigest(target, "D101", 1234));
        Assert.NotEqual(
            AutoShopWriteRegisterService.ComputeOperationDigest(target, "D100", 1234),
            AutoShopWriteRegisterService.ComputeOperationDigest(PhysicalTarget("192.0.2.21"), "D100", 1234));
    }

    [Fact]
    public async Task InvalidWireValue_FailsBeforeApprovalConsumptionOrTransport()
    {
        var verifier = new CountingApprovalVerifier();
        int transportCalls = 0;
        var service = new AutoShopWriteRegisterService(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".log"),
            new AutoShopWriteRegisterOptions
            {
                ApprovalVerifier = verifier,
                TransportFactory = (_, _) =>
                {
                    transportCalls++;
                    return Task.FromResult<Stream>(new MemoryStream());
                }
            });
        var binding = new ApprovalBinding("approval-1", "inovance-test",
            AutoShopWriteRegisterService.ApprovalActionKind, "unused", "test",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(1), "unused");

        var report = await service.WriteAsync(PhysicalTarget(), "D100", 70000,
            allowPhysicalWrite: true, approval: binding);

        Assert.False(report.Success);
        Assert.Contains("0..65535", report.Message, StringComparison.Ordinal);
        Assert.Equal(0, verifier.ConsumptionCalls);
        Assert.Equal(0, transportCalls);
    }

    [Fact]
    public async Task CallerCancellationDuringApprovalVerification_PropagatesAndDoesNotOpenTransport()
    {
        int transportCalls = 0;
        var service = new AutoShopWriteRegisterService(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".log"),
            new AutoShopWriteRegisterOptions
            {
                ApprovalVerifier = new CancellingApprovalVerifier(),
                TransportFactory = (_, _) =>
                {
                    transportCalls++;
                    return Task.FromResult<Stream>(new MemoryStream());
                }
            });
        var binding = new ApprovalBinding("approval-1", "inovance-test",
            AutoShopWriteRegisterService.ApprovalActionKind, "unused", "test",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(1), "unused");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.WriteAsync(
            PhysicalTarget(), "D100", 1234, allowPhysicalWrite: true, approval: binding,
            cancellationToken: cts.Token));

        Assert.Equal(0, transportCalls);
    }

    [Fact]
    public async Task WriteAsync_PreservesPositionalCancellationTokenOverload()
    {
        var service = new AutoShopWriteRegisterService(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".log"));

        AutoShopWriteRegisterReport report = await service.WriteAsync(
            PhysicalTarget(), "D100", 1, allowPhysicalWrite: true, cancellationToken: CancellationToken.None);

        Assert.False(report.Success);
        Assert.Contains("approvalBinding", report.Message, StringComparison.Ordinal);
    }

    private sealed class CountingApprovalVerifier : IApprovalBindingVerifier
    {
        public int ConsumptionCalls { get; private set; }

        public ApprovalVerificationResult Verify(ApprovalBinding? binding, string expectedTargetId,
            string expectedActionKind, string expectedProjectHash, DateTimeOffset? asOfUtc = null) =>
            new(false, "precheck is not execution authorization", true);

        public ValueTask<ApprovalVerificationResult> VerifyAndConsumeAsync(ApprovalBinding? binding,
            string expectedTargetId, string expectedActionKind, string expectedProjectHash,
            DateTimeOffset? asOfUtc = null, CancellationToken cancellationToken = default)
        {
            ConsumptionCalls++;
            return ValueTask.FromResult(new ApprovalVerificationResult(true, null, true,
                "test-provider", IsPhysicalApprovalValid: true));
        }
    }

    private sealed class CancellingApprovalVerifier : IApprovalBindingVerifier
    {
        public ApprovalVerificationResult Verify(ApprovalBinding? binding, string expectedTargetId,
            string expectedActionKind, string expectedProjectHash, DateTimeOffset? asOfUtc = null) =>
            new(false, "precheck is not execution authorization", true);

        public ValueTask<ApprovalVerificationResult> VerifyAndConsumeAsync(ApprovalBinding? binding,
            string expectedTargetId, string expectedActionKind, string expectedProjectHash,
            DateTimeOffset? asOfUtc = null, CancellationToken cancellationToken = default) =>
            ValueTask.FromCanceled<ApprovalVerificationResult>(cancellationToken);
    }
}
