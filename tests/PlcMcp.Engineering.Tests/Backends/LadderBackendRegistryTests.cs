using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Backends;
using PlcMcp.Engineering.Ladder;
using PlcMcp.Engineering.Models;
using PlcMcp.Engineering.Projects;
using Xunit;

namespace PlcMcp.Engineering.Tests.Backends;

/// <summary>
/// Offline ladder backend registry: the seven-vendor default set, case-insensitive lookup, duplicate/null rejection and the
/// <see cref="KeyNotFoundException"/> contract. Nothing here launches an IDE or touches a device — the registry only maps
/// vendor ids to in-process backend objects.
/// </summary>
public class LadderBackendRegistryTests
{
    private static readonly string[] DefaultVendorIds =
    [
        "codesys",
        "omron-sysmac",
        "omron-cx-programmer",
        "mitsubishi-gxworks3",
        "mitsubishi-gxworks2",
        "siemens-tia-portal",
        "siemens-smart"
    ];

    // ---- default set ---------------------------------------------------------------------

    [Fact]
    public void CreateDefault_RegistersExactlyTheSevenOfflineVendorsInOrder()
    {
        var registry = LadderBackendRegistry.CreateDefault();

        Assert.Equal(7, registry.Backends.Count);
        Assert.Equal(DefaultVendorIds, registry.Backends.Select(b => b.Identity.VendorId).ToArray());
        Assert.Equal(7, registry.Backends.Select(b => b.Identity.VendorId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void CreateDefault_UsesTheVendorIdentityConstantsOnly()
    {
        var registry = LadderBackendRegistry.CreateDefault();

        var known = new[]
        {
            VendorIdentity.Codesys, VendorIdentity.OmronSysmac, VendorIdentity.OmronCxProgrammer,
            VendorIdentity.MitsubishiGxWorks3, VendorIdentity.MitsubishiGxWorks2,
            VendorIdentity.SiemensTiaPortal, VendorIdentity.SiemensSmart
        }.Select(i => i.VendorId).ToArray();

        Assert.Equal(known, registry.Backends.Select(b => b.Identity.VendorId).ToArray());
        foreach (var backend in registry.Backends)
        {
            Assert.Contains(backend.Identity.VendorId, known);
        }
    }

    [Fact]
    public void CreateDefault_NeverAdvertisesInovanceKeyenceOrAutoShop()
    {
        var registry = LadderBackendRegistry.CreateDefault();

        foreach (var backend in registry.Backends)
        {
            var identity = backend.Identity;
            var typeName = backend.GetType().FullName ?? backend.GetType().Name;
            var productLines = string.Join(" | ", identity.ProductLines);

            Assert.DoesNotContain("inovance", identity.VendorId, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("keyence", identity.VendorId, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("autoshop", typeName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("inovance", typeName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("keyence", typeName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("inovance", identity.DisplayName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("keyence", identity.DisplayName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("autoshop", identity.DisplayName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("inovance", productLines, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("keyence", productLines, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void CreateDefault_EveryBackendIsReachableByIdentityKey()
    {
        var registry = LadderBackendRegistry.CreateDefault();

        foreach (var backend in registry.Backends)
        {
            Assert.True(registry.TryGet(backend.Identity.VendorId, out var resolved), backend.Identity.VendorId);
            Assert.Same(backend, resolved);
            Assert.Same(backend, registry.GetRequired(backend.Identity.VendorId));
        }
    }

    [Fact]
    public void CreateDefault_EveryBackendCapabilityReportClaimsItsOwnIdentity()
    {
        var registry = LadderBackendRegistry.CreateDefault();

        foreach (var backend in registry.Backends)
        {
            var report = backend.GetCapabilities();
            Assert.Equal(backend.Identity.VendorId, report.Identity.VendorId);
            Assert.NotNull(report.Capabilities);
            Assert.NotEmpty(report.Capabilities);
            // Offline build: no backend may claim a vendor tool or PLC produced evidence on this machine.
            Assert.Empty(report.VerifiedOn);
            Assert.False(report.HasRealVerification);
        }
    }

    [Fact]
    public void CreateDefault_ReturnsIndependentInstances()
    {
        var first = LadderBackendRegistry.CreateDefault();
        var second = LadderBackendRegistry.CreateDefault();

        Assert.NotSame(first, second);
        for (var i = 0; i < first.Backends.Count; i++)
        {
            Assert.NotSame(first.Backends[i], second.Backends[i]);
            Assert.Equal(first.Backends[i].Identity.VendorId, second.Backends[i].Identity.VendorId);
        }
    }

    // ---- lookup --------------------------------------------------------------------------

    [Theory]
    [InlineData("codesys", "codesys")]
    [InlineData("CODESYS", "codesys")]
    [InlineData("Codesys", "codesys")]
    [InlineData("CoDeSyS", "codesys")]
    [InlineData("  codesys  ", "codesys")]
    [InlineData("OMRON-SYSMAC", "omron-sysmac")]
    [InlineData("Omron-Cx-Programmer", "omron-cx-programmer")]
    [InlineData("MITSUBISHI-GXWORKS3", "mitsubishi-gxworks3")]
    [InlineData("Mitsubishi-GxWorks2", "mitsubishi-gxworks2")]
    [InlineData("SIEMENS-TIA-PORTAL", "siemens-tia-portal")]
    [InlineData("Siemens-Smart", "siemens-smart")]
    public void TryGet_IsCaseInsensitive(string lookup, string expectedVendorId)
    {
        var registry = LadderBackendRegistry.CreateDefault();

        Assert.True(registry.TryGet(lookup, out var backend));
        Assert.NotNull(backend);
        Assert.Equal(expectedVendorId, backend!.Identity.VendorId);
        Assert.Same(backend, registry.GetRequired(lookup));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("siemens")]
    [InlineData("codesys-v3")]
    [InlineData("mitsubishi")]
    [InlineData("inovance")]
    [InlineData("keyence")]
    [InlineData("autoshop")]
    [InlineData("omron-cx")]
    public void TryGet_UnknownOrEmptyId_ReturnsFalse(string lookup)
    {
        var registry = LadderBackendRegistry.CreateDefault();

        Assert.False(registry.TryGet(lookup, out var backend));
        Assert.Null(backend);
    }

    [Fact]
    public void TryGet_NullId_ReturnsFalseWithoutThrowing()
    {
        var registry = LadderBackendRegistry.CreateDefault();

        Assert.False(registry.TryGet(null, out var backend));
        Assert.Null(backend);
    }

    [Fact]
    public void GetRequired_UnknownId_ThrowsKeyNotFoundExceptionNamingTheId()
    {
        var registry = LadderBackendRegistry.CreateDefault();

        var exception = Assert.Throws<KeyNotFoundException>(() => registry.GetRequired("nosuch-vendor"));

        Assert.Contains("nosuch-vendor", exception.Message, StringComparison.Ordinal);
        Assert.Contains("codesys", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void GetRequired_EmptyId_ThrowsKeyNotFoundException(string lookup)
    {
        var registry = LadderBackendRegistry.CreateDefault();

        Assert.Throws<KeyNotFoundException>(() => registry.GetRequired(lookup));
    }

    [Fact]
    public void GetRequired_NullId_ThrowsKeyNotFoundException()
    {
        var registry = LadderBackendRegistry.CreateDefault();

        Assert.Throws<KeyNotFoundException>(() => registry.GetRequired(null!));
    }

    // ---- construction rules --------------------------------------------------------------

    [Fact]
    public void Constructor_PreservesGivenOrder()
    {
        var a = FakeBackend.Create("gamma");
        var b = FakeBackend.Create("alpha");
        var c = FakeBackend.Create("beta");

        var registry = new LadderBackendRegistry([a, b, c]);

        Assert.Equal(new[] { "gamma", "alpha", "beta" }, registry.Backends.Select(x => x.Identity.VendorId).ToArray());
        Assert.Same(a, registry.GetRequired("GAMMA"));
    }

    [Fact]
    public void Constructor_CopiesTheSourceCollection()
    {
        var source = new List<ILadderEngineeringBackend> { FakeBackend.Create("alpha") };
        var registry = new LadderBackendRegistry(source);

        source.Add(FakeBackend.Create("beta"));

        Assert.Single(registry.Backends);
        Assert.False(registry.TryGet("beta", out _));
    }

    [Fact]
    public void Backends_IsReadOnly()
    {
        var registry = LadderBackendRegistry.CreateDefault();

        var asList = Assert.IsAssignableFrom<IList<ILadderEngineeringBackend>>(registry.Backends);
        Assert.True(asList.IsReadOnly);
    }

    [Fact]
    public void Constructor_AcceptsEmptySequence()
    {
        var registry = new LadderBackendRegistry([]);

        Assert.Empty(registry.Backends);
        Assert.False(registry.TryGet("codesys", out _));
        Assert.Throws<KeyNotFoundException>(() => registry.GetRequired("codesys"));
    }

    [Fact]
    public void Constructor_RejectsNullSequence()
    {
        Assert.Throws<ArgumentNullException>(() => new LadderBackendRegistry(null!));
    }

    [Fact]
    public void Constructor_RejectsNullElement()
    {
        Assert.Throws<ArgumentException>(() => new LadderBackendRegistry([FakeBackend.Create("alpha"), null!]));
    }

    [Fact]
    public void Constructor_RejectsDuplicateVendorId()
    {
        var exception = Assert.Throws<ArgumentException>(
            () => new LadderBackendRegistry([FakeBackend.Create("alpha"), FakeBackend.Create("alpha")]));

        Assert.Contains("alpha", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Constructor_RejectsDuplicateVendorIdIgnoringCase()
    {
        Assert.Throws<ArgumentException>(
            () => new LadderBackendRegistry([FakeBackend.Create("Codesys"), FakeBackend.Create("CODESYS")]));
    }

    [Fact]
    public void Constructor_RejectsDuplicateAgainstDefaultBackend()
    {
        Assert.Throws<ArgumentException>(
            () => new LadderBackendRegistry([new FakeBackend(VendorIdentity.Codesys), new FakeBackend(VendorIdentity.Codesys)]));
    }

    [Fact]
    public void Constructor_RejectsNullIdentity()
    {
        Assert.Throws<ArgumentException>(() => new LadderBackendRegistry([new FakeBackend(null)]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_RejectsEmptyVendorId(string vendorId)
    {
        Assert.Throws<ArgumentException>(
            () => new LadderBackendRegistry([new FakeBackend(new VendorIdentity(vendorId, PlcVendor.Generic, "Fake", ["1.0"]))]));
    }

    // ---- test double ---------------------------------------------------------------------

    /// <summary>Backend stub: only <see cref="Identity"/> matters to the registry; every other member is never called.</summary>
    private sealed class FakeBackend : ILadderEngineeringBackend
    {
        public FakeBackend(VendorIdentity? identity) => Identity = identity!;

        public VendorIdentity Identity { get; }

        public static FakeBackend Create(string vendorId)
            => new(new VendorIdentity(vendorId, PlcVendor.Generic, $"Fake {vendorId}", ["1.0"]));

        public LadderBackendCapabilityReport GetCapabilities() => throw new NotSupportedException("Not used by the registry.");

        public Task<GenerationResult> GenerateProjectAsync(
            EngineeringProject project,
            LadderProgram program,
            EngineeringTarget target,
            string outputDirectory,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Not used by the registry.");

        public Task<LadderImportResult> ImportAsync(string path, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Not used by the registry.");

        public Task<BuildJobResult> BuildAsync(GenerationResult generation, EngineeringTarget target, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("Not used by the registry.");
    }
}
