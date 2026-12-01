using System.Security.Cryptography;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Backends.Codesys;
using PlcMcp.Engineering.Backends.Mitsubishi.GxWorks2;
using PlcMcp.Engineering.Backends.Mitsubishi.GxWorks3;
using PlcMcp.Engineering.Backends.Omron.Cx;
using PlcMcp.Engineering.Backends.Omron.Sysmac;
using PlcMcp.Engineering.Backends.Siemens.Smart;
using PlcMcp.Engineering.Backends.Siemens.Tia;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;

namespace PlcMcp.Engineering.Tests.Backends;

/// <summary>
/// Cross-brand capability matrix of the offline engineering backend layer. One table entry per shipped brand
/// (CODESYS, Omron Sysmac, Omron CX-Programmer, Mitsubishi GX Works3, Mitsubishi GX Works2, Siemens TIA Portal,
/// Siemens STEP 7-Micro/WIN SMART) is driven through the same vendor-neutral project/ladder program, and the assertions
/// are the honesty contract of <see cref="ILadderEngineeringBackend"/> rather than vendor behaviour:
/// <list type="bullet">
/// <item>the identity set is exactly those seven brands — Inovance and Keyence are NOT in this layer and no backend
/// accepts a target that claims one of them;</item>
/// <item><c>VerifiedOn</c> is empty for every brand and the offline disclaimer is stamped on every report;</item>
/// <item>Generate / Import / Build never report evidence above <see cref="VerificationEvidence.FormatChecked"/>
/// (PLCmcp's own reader re-read the bytes); nothing here is an import, a compile or a device run;</item>
/// <item>Build never returns <see cref="BuildStatus.Succeeded"/> — no vendor compiler was invoked;</item>
/// <item>artifacts really exist on disk with the byte length and SHA-256 the backend reported.</item>
/// </list>
/// There is no backend registry in this build, so the matrix enumerates the concrete backends directly. No vendor IDE
/// and no PLC exists on the machine running these tests: nothing in this file proves that a vendor tool accepts the
/// output, and no such claim is made.
/// </summary>
public class EngineeringBackendCapabilityMatrixTests : IDisposable
{
    private const string InovanceProbeVendorId = "inovance-autoshop";

    // The six feature names every backend must declare. Hard-coded on purpose: a new LadderBackendFeatures constant must
    // be added to this table (and documented) instead of silently missing from one brand's report.
    private static readonly string[] ExpectedFeatures =
    [
        LadderBackendFeatures.Generate,
        LadderBackendFeatures.Import,
        LadderBackendFeatures.Build,
        LadderBackendFeatures.Symbols,
        LadderBackendFeatures.ProgramText,
        LadderBackendFeatures.DeviceComments
    ];

    // The seven brands this layer ships and documents. Order is documentation order, not precedence.
    private static readonly string[] ExpectedVendorIds =
    [
        "codesys",
        "omron-sysmac",
        "omron-cx-programmer",
        "mitsubishi-gxworks3",
        "mitsubishi-gxworks2",
        "siemens-tia-portal",
        "siemens-smart"
    ];

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "plcmcp-w29-matrix-" + Guid.NewGuid().ToString("N"));

    public EngineeringBackendCapabilityMatrixTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a leftover temp directory must never fail a test run.
        }
        GC.SuppressFinalize(this);
    }

    // ---- fixtures ------------------------------------------------------------------------------------------------

    /// <summary>One matrix row: the backend, the target that belongs to it, and whether it needs declared devices.</summary>
    private sealed record MatrixRow(ILadderEngineeringBackend Backend, EngineeringTarget Target, bool NeedsMitsubishiDevices);

    private static MatrixRow Row(ILadderEngineeringBackend backend, string cpuType) =>
        new(backend, TargetFor(backend.Identity, cpuType), backend.Identity.VendorId == "mitsubishi-gxworks2");

    private static EngineeringTarget TargetFor(VendorIdentity identity, string cpuType) => new()
    {
        VendorId = identity.VendorId,
        ProductLine = identity.ProductLines[0],
        CpuType = cpuType,
        ProjectName = "MatrixDemo"
    };

    /// <summary>The seven shipped offline engineering backends, constructed without any vendor tool.</summary>
    private static IReadOnlyList<MatrixRow> Matrix() =>
    [
        Row(new CodesysEngineeringBackend(), "CODESYS Control Win V3 x64"),
        Row(new SysmacStudioEngineeringBackend(), "NJ101-1000"),
        Row(new CxMnemonicBackend(), "CP1H"),
        Row(new GxWorks3EngineeringBackend(), "R08CPU"),
        Row(new GxWorks2EngineeringBackend(), "FX3U-32MT/ES"),
        Row(new TiaPortalEngineeringBackend(), "CPU 1214C DC/DC/DC"),
        Row(new SmartLadderEngineeringBackend(), "CPU SR20")
    ];

    private static MatrixRow RowFor(string vendorId) =>
        Matrix().Single(r => r.Backend.Identity.VendorId == vendorId);

    public static IEnumerable<object[]> ShippedBrandIds =>
        Matrix().Select(row => new object[] { row.Backend.Identity.VendorId });

    private static LadderConnection Edge(string from, string to) =>
        new(from, LadderElement.OutPort, to, LadderElement.InPort);

    /// <summary>
    /// The same two networks for every brand: a start/stop seal-in coil and a follow-up coil. Only contacts, a
    /// normally-closed contact and coils, i.e. the subset every backend declares as Supported.
    /// </summary>
    private static LadderProgram MatrixProgram() => new(
        "MatrixMain",
        "Seven-brand capability matrix program",
        [
            new LadderNetwork(
                "N1", "Start / stop with seal-in", null,
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "c1", Variable = "Start" },
                    new NormallyClosedContact { Id = "c2", Variable = "Stop" },
                    new OutputCoil { Id = "m1", Variable = "Run" },
                    PowerRailRight.Create()
                ],
                [Edge(LadderNetwork.LeftRailId, "c1"), Edge("c1", "c2"), Edge("c2", "m1")],
                []),
            new LadderNetwork(
                "N2", "Run lamp", null,
                [
                    PowerRailLeft.Create(),
                    new NormallyOpenContact { Id = "c3", Variable = "Run" },
                    new OutputCoil { Id = "l1", Variable = "Lamp" },
                    PowerRailRight.Create()
                ],
                [Edge(LadderNetwork.LeftRailId, "c3"), Edge("c3", "l1")],
                [])
        ]);

    /// <summary>
    /// One vendor-neutral project. <paramref name="withDeviceAddresses"/> adds MELSEC devices because the GX Works2
    /// backend refuses to invent device addresses (every other backend maps or auto-allocates on its own).
    /// </summary>
    private static EngineeringProject MatrixProject(bool withDeviceAddresses) => new()
    {
        ProjectId = "PRJ-MATRIX",
        Title = "Offline capability matrix fixture",
        Variables = withDeviceAddresses
            ?
            [
                V("Start", VariableKind.Input, "X0", "Start push button"),
                V("Stop", VariableKind.Input, "X1", "Stop push button"),
                V("Run", VariableKind.Output, "Y0", "Run contactor"),
                V("Lamp", VariableKind.Output, "Y1", "Run lamp")
            ]
            :
            [
                V("Start", VariableKind.Input, null, "Start push button"),
                V("Stop", VariableKind.Input, null, "Stop push button"),
                V("Run", VariableKind.Output, null, "Run contactor"),
                V("Lamp", VariableKind.Output, null, "Run lamp")
            ]
    };

    private static VariableDefinition V(string name, VariableKind kind, string? address, string? comment) => new()
    {
        Name = name,
        DataType = "BOOL",
        Kind = kind,
        Address = address,
        Comment = comment
    };

    private string DirectoryFor(string vendorId)
    {
        var directory = Path.Combine(_root, vendorId);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private async Task<GenerationResult> GenerateAsync(MatrixRow row, string? vendorIdOverride = null)
    {
        var target = vendorIdOverride is null
            ? row.Target
            : row.Target with { VendorId = vendorIdOverride };
        return await row.Backend.GenerateProjectAsync(
            MatrixProject(row.NeedsMitsubishiDevices),
            MatrixProgram(),
            target,
            DirectoryFor(row.Backend.Identity.VendorId));
    }

    // ---- identity matrix -----------------------------------------------------------------------------------------

    [Fact]
    public void Matrix_IsExactlyTheSevenShippedBrands()
    {
        var backendIds = Matrix().Select(r => r.Backend.Identity.VendorId).ToList();

        Assert.Equal(7, backendIds.Count);
        Assert.Equal(backendIds.Count, backendIds.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(ExpectedVendorIds.OrderBy(id => id, StringComparer.Ordinal),
            backendIds.OrderBy(id => id, StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(ShippedBrandIds))]
    public void EveryBrand_HasAConsistentVendorIdentity(string vendorId)
    {
        var identity = RowFor(vendorId).Backend.Identity;

        Assert.Equal(vendorId, identity.VendorId);
        Assert.False(string.IsNullOrWhiteSpace(identity.DisplayName));
        Assert.NotEmpty(identity.ProductLines);
        Assert.All(identity.ProductLines, line => Assert.False(string.IsNullOrWhiteSpace(line)));
    }

    [Theory]
    [MemberData(nameof(ShippedBrandIds))]
    public async Task EveryBrand_ReportsAForeignVendorTargetWithoutRaisingEvidence(string vendorId)
    {
        var row = RowFor(vendorId);

        // An Inovance target is the sharpest probe: Inovance has no engineering backend in this layer, so no shipped
        // backend may accept it silently. The mismatch must be visible in the diagnostics and must never raise evidence.
        var result = await GenerateAsync(row, InovanceProbeVendorId);

        var mismatch = result.Diagnostics.FirstOrDefault(
            d => d.Message.Contains(InovanceProbeVendorId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(mismatch);
        Assert.True(result.Evidence <= VerificationEvidence.FormatChecked,
            $"'{vendorId}' reported '{result.Evidence}' evidence for a foreign target.");
    }

    [Fact]
    public async Task ForeignVendorTarget_HardFailsEveryBrand()
    {
        // A backend must reject a foreign target, even when it can write syntactically valid files.
        foreach (var row in Matrix())
        {
            var vendorId = row.Backend.Identity.VendorId;
            var result = await GenerateAsync(row, InovanceProbeVendorId);
            var mismatch = Assert.Single(
                result.Diagnostics,
                d => d.Message.Contains(InovanceProbeVendorId, StringComparison.OrdinalIgnoreCase));

            Assert.Equal(DiagnosticSeverity.Error, mismatch.Severity);
            Assert.Equal(GenerationStatus.Failed, result.Status);
            if (vendorId == VendorIdentity.SiemensTiaPortal.VendorId) Assert.Empty(result.Artifacts);
        }
    }

    [Fact]
    public void Matrix_ExcludesInovanceAndKeyence()
    {
        foreach (var identity in Matrix().Select(r => r.Backend.Identity))
        {
            var texts = new[] { identity.VendorId, identity.DisplayName }
                .Concat(identity.ProductLines)
                .ToList();

            Assert.DoesNotContain(texts, t => t.Contains("inovance", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(texts, t => t.Contains("keyence", StringComparison.OrdinalIgnoreCase));

            // Inovance exists as a protocol-level vendor enum; the engineering layer must still ship no backend for it.
            Assert.NotEqual(PlcVendor.Inovance, identity.Vendor);
        }

        var ids = Matrix().Select(r => r.Backend.Identity.VendorId).ToList();
        Assert.DoesNotContain("inovance", ids);
        Assert.DoesNotContain("keyence", ids);
    }

    // ---- capability reports --------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(ShippedBrandIds))]
    public void EveryBrand_DeclaresTheFullFeatureTableWithAStatusAndNote(string vendorId)
    {
        var report = RowFor(vendorId).Backend.GetCapabilities();

        Assert.Equal(vendorId, report.Identity.VendorId);
        Assert.Equal(ExpectedFeatures.OrderBy(f => f, StringComparer.Ordinal),
            report.Capabilities.Select(c => c.Feature).OrderBy(f => f, StringComparer.Ordinal));
        Assert.Equal(ExpectedFeatures.Length, report.Capabilities.Select(c => c.Feature).Distinct(StringComparer.Ordinal).Count());

        foreach (var capability in report.Capabilities)
        {
            Assert.True(Enum.IsDefined(capability.Status), $"'{vendorId}' reported an undefined capability status.");
            Assert.False(string.IsNullOrWhiteSpace(capability.Note),
                $"'{vendorId}' declared '{capability.Feature}' without a note explaining the limit.");
        }

        Assert.NotNull(report.StatusOf(LadderBackendFeatures.Generate));
        Assert.NotNull(report.StatusOf(LadderBackendFeatures.Import));
        Assert.NotNull(report.StatusOf(LadderBackendFeatures.Build));
    }

    [Theory]
    [MemberData(nameof(ShippedBrandIds))]
    public void EveryBrand_ClaimsNoRealVerificationAndCarriesTheOfflineDisclaimer(string vendorId)
    {
        var report = RowFor(vendorId).Backend.GetCapabilities();

        // No vendor tool and no PLC was available: VerifiedOn must stay empty so no brand can claim Imported/Compiled.
        Assert.Empty(report.VerifiedOn);
        Assert.False(report.HasRealVerification);
        Assert.Equal(LadderBackendDisclaimers.Default, report.Disclaimer);
        Assert.Contains("Offline generation only", report.Disclaimer, StringComparison.Ordinal);
        Assert.NotEmpty(report.RequiredTools);
    }

    // ---- generation ----------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(ShippedBrandIds))]
    public async Task EveryBrand_GeneratesRealArtifactsButNeverBeyondFormatChecked(string vendorId)
    {
        var row = RowFor(vendorId);
        var directory = DirectoryFor(vendorId);

        var result = await row.Backend.GenerateProjectAsync(
            MatrixProject(row.NeedsMitsubishiDevices),
            MatrixProgram(),
            row.Target,
            directory);

        Assert.True(result.Status != GenerationStatus.Failed,
            $"'{vendorId}' failed to generate offline: {string.Join(" | ", result.Diagnostics.Select(d => d.Code + ": " + d.Message))}");
        Assert.NotEmpty(result.Artifacts);
        Assert.True(result.Evidence <= VerificationEvidence.FormatChecked,
            $"'{vendorId}' reported '{result.Evidence}' for pure offline generation.");
        Assert.NotEqual(VerificationEvidence.Imported, result.Evidence);
        Assert.NotEqual(VerificationEvidence.Compiled, result.Evidence);
        Assert.NotEqual(VerificationEvidence.VerifiedOnDevice, result.Evidence);

        // Generated stays Generated unless PLCmcp's own reader accepted every produced file.
        if (result.Evidence == VerificationEvidence.FormatChecked)
        {
            Assert.NotEmpty(result.FormatChecks);
            Assert.All(result.FormatChecks, check => Assert.True(check.Passed,
                $"'{vendorId}' claimed FormatChecked while '{check.Checker}' failed: {check.Summary}"));
        }

        AssertArtifactsAreOnDiskWithTheReportedHashes(vendorId, directory, result);
    }

    private static void AssertArtifactsAreOnDiskWithTheReportedHashes(
        string vendorId, string directory, GenerationResult result)
    {
        foreach (var artifact in result.Artifacts)
        {
            var fullPath = Path.Combine(
                directory, artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar));

            Assert.True(File.Exists(fullPath),
                $"'{vendorId}' listed artifact '{artifact.RelativePath}' that was not written.");
            var bytes = File.ReadAllBytes(fullPath);
            Assert.Equal(artifact.ByteLength, bytes.LongLength);
            var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            Assert.Equal(artifact.Sha256, sha256);
        }
    }

    // ---- import --------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(ShippedBrandIds))]
    public async Task EveryBrand_ImportStaysAtOrBelowFormatChecked(string vendorId)
    {
        var row = RowFor(vendorId);
        var generation = await GenerateAsync(row);
        Assert.NotEmpty(generation.Artifacts);

        // Import the backend's own first artifact: the honest outcome is either "not readable by this backend" (error
        // diagnostic) or a PLCmcp-local readback — never a vendor import.
        var source = Path.Combine(
            DirectoryFor(vendorId),
            generation.Artifacts[0].RelativePath.Replace('/', Path.DirectorySeparatorChar));

        var import = await row.Backend.ImportAsync(source);

        Assert.True(import.Evidence <= VerificationEvidence.FormatChecked,
            $"'{vendorId}' reported '{import.Evidence}' evidence for an offline import.");
        if (import.Success)
        {
            // The strongest achievable level without a vendor tool is a readback of PLCmcp's own artifact.
            Assert.Equal(VerificationEvidence.FormatChecked, import.Evidence);
        }
        else
        {
            // Not-readable is reported explicitly: an Error, or a Warning when a brand recognised the file but has no
            // reverse mapping into the IR (TIA Portal detects PLCopen and still imports nothing).
            Assert.Contains(import.Diagnostics, d => d.Severity != DiagnosticSeverity.Info);
        }
    }

    // ---- build ---------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(ShippedBrandIds))]
    public async Task EveryBrand_BuildIsUnavailableAndNeverClaimsAVendorCompile(string vendorId)
    {
        var row = RowFor(vendorId);
        var generation = await GenerateAsync(row);

        var build = await row.Backend.BuildAsync(generation, row.Target);

        // No vendor compiler exists on the test machine, so a "Succeeded" build would be a lie.
        Assert.NotEqual(BuildStatus.Succeeded, build.Status);
        Assert.True(build.Evidence <= VerificationEvidence.FormatChecked,
            $"'{vendorId}' reported '{build.Evidence}' evidence for a build that never ran.");
        Assert.False(string.IsNullOrWhiteSpace(build.Summary));
    }
}
