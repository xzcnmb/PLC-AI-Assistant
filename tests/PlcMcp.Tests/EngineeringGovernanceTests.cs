using PlcMcp.Engineering.Backends;
using PlcMcp.Server.Governance;

namespace PlcMcp.Tests;

/// <summary>
/// W25 governance wiring: <c>--engineering-enable</c> must default to OFF, must only add an offline
/// <c>&lt;data&gt;/engineering</c> sandbox root, and must never change existing option/AutoShop behaviour or
/// cause any IDE/device/network activity at construction time.
/// </summary>
public sealed class EngineeringGovernanceTests
{
    /// <summary>The seven offline vendor ids of <see cref="VendorIdentity"/>, in registry order.</summary>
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

    private static string NewRoot() =>
        Path.Combine(Path.GetTempPath(), "plcmcp_eng_gov_" + Guid.NewGuid().ToString("N"));

    private static string NormalizeRoot(string root) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    /// <summary>Relative, sorted list of every file-system entry below <paramref name="root"/>.</summary>
    private static List<string> Snapshot(string root)
    {
        if (!Directory.Exists(root))
        {
            return [];
        }

        var full = NormalizeRoot(root);
        return Directory
            .EnumerateFileSystemEntries(full, "*", SearchOption.AllDirectories)
            .Select(entry => Path.GetRelativePath(full, entry))
            .OrderBy(entry => entry, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void Cleanup(string root)
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
            // best-effort temp cleanup
        }
        catch (UnauthorizedAccessException)
        {
            // best-effort temp cleanup
        }
    }

    [Fact]
    public void DefaultConstruction_LeavesEngineeringDisabledAndCreatesNoEngineeringDirectory()
    {
        var root = NewRoot();
        try
        {
            var governance = new ServerGovernanceServices(root);

            Assert.False(governance.EngineeringEnabled);
            Assert.Equal(Path.Combine(NormalizeRoot(root), "engineering"), governance.EngineeringRoot);
            Assert.False(Directory.Exists(governance.EngineeringRoot));
            Assert.DoesNotContain(
                Directory.EnumerateDirectories(governance.DataRoot).Select(Path.GetFileName),
                name => string.Equals(name, "engineering", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void EnabledConstruction_CreatesAnEmptyEngineeringRootBelowDataRoot()
    {
        var root = NewRoot();
        try
        {
            var governance = new ServerGovernanceServices(root, enableEngineering: true);
            var dataRoot = NormalizeRoot(root);

            Assert.True(governance.EngineeringEnabled);
            Assert.Equal(dataRoot, NormalizeRoot(governance.DataRoot));
            Assert.Equal(Path.Combine(dataRoot, "engineering"), NormalizeRoot(governance.EngineeringRoot));
            Assert.StartsWith(dataRoot + Path.DirectorySeparatorChar, governance.EngineeringRoot, StringComparison.OrdinalIgnoreCase);
            Assert.True(Directory.Exists(governance.EngineeringRoot));
            Assert.Empty(Directory.EnumerateFileSystemEntries(governance.EngineeringRoot));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void EnabledConstruction_KeepsEngineeringRootInsideANestedDataRoot()
    {
        var root = Path.Combine(NewRoot(), "nested", "data");
        try
        {
            var governance = new ServerGovernanceServices(root, enableEngineering: true);
            var dataRoot = NormalizeRoot(root);

            Assert.Equal(dataRoot, NormalizeRoot(governance.DataRoot));
            Assert.StartsWith(dataRoot + Path.DirectorySeparatorChar, governance.EngineeringRoot, StringComparison.OrdinalIgnoreCase);
            Assert.True(Directory.Exists(governance.EngineeringRoot));
            Assert.Empty(Directory.EnumerateFileSystemEntries(governance.EngineeringRoot));
        }
        finally
        {
            Cleanup(Path.GetDirectoryName(Path.GetDirectoryName(root))!);
        }
    }

    [Fact]
    public void EnabledConstruction_IsIdempotentAndReusesAnExistingEngineeringRoot()
    {
        var root = NewRoot();
        try
        {
            var first = new ServerGovernanceServices(root, enableEngineering: true);
            var markerDir = Path.Combine(first.EngineeringRoot, "existing-artifact");
            Directory.CreateDirectory(markerDir);

            var second = new ServerGovernanceServices(root, enableEngineering: true);

            Assert.True(second.EngineeringEnabled);
            Assert.Equal(first.EngineeringRoot, second.EngineeringRoot);
            Assert.True(Directory.Exists(markerDir));

            // Disabling around an existing directory must not delete or otherwise touch it.
            var disabled = new ServerGovernanceServices(root);
            Assert.False(disabled.EngineeringEnabled);
            Assert.True(Directory.Exists(markerDir));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void EnabledConstruction_AddsOnlyTheEmptyEngineeringDirectoryComparedToTheDefaultLayout()
    {
        var disabledRoot = NewRoot();
        var enabledRoot = NewRoot();
        try
        {
            var disabled = new ServerGovernanceServices(disabledRoot);
            var disabledEntries = Snapshot(disabled.DataRoot);
            var enabled = new ServerGovernanceServices(enabledRoot, enableEngineering: true);
            var enabledEntries = Snapshot(enabled.DataRoot);

            var added = enabledEntries.Except(disabledEntries, StringComparer.OrdinalIgnoreCase).ToList();
            Assert.Equal("engineering", Assert.Single(added));
            Assert.Equal(disabledEntries, enabledEntries.Except(added, StringComparer.OrdinalIgnoreCase).ToList());
        }
        finally
        {
            Cleanup(disabledRoot);
            Cleanup(enabledRoot);
        }
    }

    [Fact]
    public void ExistingConstructorCallSites_StillCompileWithTheNewTrailingOptionalParameter()
    {
        var root = NewRoot();
        try
        {
            // Positional call with every pre-W25 parameter and no engineering argument.
            var governance = new ServerGovernanceServices(
                root, null, null, null, null, null, null, null, null, null, true, true);

            Assert.False(governance.EngineeringEnabled);
            Assert.Null(governance.AutoShopBridge);
            Assert.False(Directory.Exists(governance.EngineeringRoot));

            // Enabling engineering must not switch on any AutoShop behaviour by itself.
            var enabled = new ServerGovernanceServices(root, enableEngineering: true);
            Assert.True(enabled.EngineeringEnabled);
            Assert.Null(enabled.AutoShopBridge);
            Assert.Null(enabled.AutoShopInject);
            Assert.Null(enabled.AutoShopSimulator);
            Assert.Null(enabled.AutoShopWriteRegister);
            Assert.False(enabled.AllowPhysicalWrite);
            Assert.False(enabled.AllowPhysicalDownload);
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void LadderBackends_ExposeExactlyTheSevenOfflineVendors()
    {
        var root = NewRoot();
        try
        {
            var registry = new ServerGovernanceServices(root, enableEngineering: true).LadderBackends;

            Assert.Equal(7, registry.Backends.Count);
            Assert.Equal(ExpectedVendorIds, registry.Backends.Select(backend => backend.Identity.VendorId).ToArray());
            Assert.Equal(
                7,
                registry.Backends.Select(backend => backend.Identity.VendorId).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            // The registry key set is exactly the VendorIdentity key set: no invented ids, and the
            // Inovance/AutoShop and Keyence vendors are deliberately absent.
            Assert.Equal(
                new[]
                {
                    VendorIdentity.Codesys.VendorId,
                    VendorIdentity.OmronSysmac.VendorId,
                    VendorIdentity.OmronCxProgrammer.VendorId,
                    VendorIdentity.MitsubishiGxWorks3.VendorId,
                    VendorIdentity.MitsubishiGxWorks2.VendorId,
                    VendorIdentity.SiemensTiaPortal.VendorId,
                    VendorIdentity.SiemensSmart.VendorId
                },
                ExpectedVendorIds);
            Assert.DoesNotContain(
                registry.Backends,
                backend => backend.Identity.VendorId.Contains("inovance", StringComparison.OrdinalIgnoreCase)
                    || backend.Identity.VendorId.Contains("autoshop", StringComparison.OrdinalIgnoreCase)
                    || backend.Identity.VendorId.Contains("keyence", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void LadderBackends_ResolveCaseInsensitivelyAndRejectUnknownVendors()
    {
        var root = NewRoot();
        try
        {
            var registry = new ServerGovernanceServices(root, enableEngineering: true).LadderBackends;

            foreach (var vendorId in ExpectedVendorIds)
            {
                var backend = registry.GetRequired(vendorId);
                Assert.Equal(vendorId, backend.Identity.VendorId);
                Assert.Same(backend, registry.GetRequired(vendorId.ToUpperInvariant()));
                Assert.True(registry.TryGet("  " + vendorId + "  ", out var trimmed));
                Assert.Same(backend, trimmed);
            }

            Assert.False(registry.TryGet("inovance-autoshop", out _));
            Assert.False(registry.TryGet("keyence", out _));
            Assert.False(registry.TryGet(null, out _));
            Assert.False(registry.TryGet("   ", out _));
            Assert.Throws<KeyNotFoundException>(() => registry.GetRequired("inovance-autoshop"));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void RegistryConstruction_IsOfflineAndWritesNothing()
    {
        var root = NewRoot();
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "marker.txt"), "baseline");
            var before = Snapshot(root);

            var registry = LadderBackendRegistry.CreateDefault();
            var ids = registry.Backends.Select(backend => backend.Identity.VendorId).ToArray();
            foreach (var vendorId in ids)
            {
                _ = registry.GetRequired(vendorId).Identity.DisplayName;
            }

            Assert.Equal(7, ids.Length);
            Assert.Equal(before, Snapshot(root));
        }
        finally
        {
            Cleanup(root);
        }
    }

    [Fact]
    public void DisabledConstruction_WritesNothingOutsideThePreExistingDataRootLayout()
    {
        var root = NewRoot();
        try
        {
            var governance = new ServerGovernanceServices(root);
            var entries = Snapshot(governance.DataRoot);

            Assert.DoesNotContain(
                entries,
                entry => entry.StartsWith("engineering", StringComparison.OrdinalIgnoreCase));

            // Same construction twice in the same data root is stable: no extra layout appears.
            _ = new ServerGovernanceServices(root);
            Assert.Equal(entries, Snapshot(governance.DataRoot));
        }
        finally
        {
            Cleanup(root);
        }
    }
}
