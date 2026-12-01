using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlcMcp.Engineering.Inovance;

namespace PlcMcp.Engineering.Tests;

/// <summary>
/// Tests for the read-only AutoShop/H3U runtime doctor (<see cref="AutoShopRuntimeDoctor"/>).
///
/// Everything here is file-system and SHA-256 only: no AutoShop process is started, no vendor DLL
/// is loaded, no PLC is contacted, and the real installation is never written to. Two families of
/// cases exist:
///
/// 1. The <b>real pinned profile</b> shipped in <c>tools/InovanceAutoShop/upstream/</c> must be
///    recognised (identity, version evidence, profile digest) and must fail closed when the
///    installed vendor DLLs are a different AutoShop version — which is the situation on this
///    machine (installed 4.12.0.2 vs pinned 4.10.2.4).
/// 2. Synthetic profiles prove that even an internally self-consistent profile with attacker-chosen
///    DLL hashes is refused by the immutable upstream profile SHA-256 pin. Malformed profiles are
///    still rejected by the strict parser before any vendor component is inspected.
///
/// A synthetic install cannot prove a match for the real vendor DLL hashes, so no synthetic profile
/// is allowed to make the native runtime gate pass.
///
/// A passing static doctor result (which this host cannot obtain) would still not mean IDE/compiler/CPU acceptance.
///
/// A passing doctor result is deliberately never treated as IDE/compiler/CPU acceptance; the
/// last group of assertions pins that limitation.
/// </summary>
public sealed class InovanceReuseDoctorTests : IDisposable
{
    private const string PinnedProfileId = "h3u-4.10.2.4-local-1";
    private const string PinnedProfileSha256 = "156ccb3094b2fa59f148a8af54b2eaa5a9dab3e32e6893c9c29b10a19318d7f0";
    private const string PinnedMfcSha256 = "15f5fc2344334e5b6e21b08d707403acae57bb08320f544c38eda9f0aa2ea31c";
    private const string PinnedH3uDeviceSha256 = "bea73606012e21f3ddb907f6b88b7e1111ff002159fa28109355caf14306ffd0";

    private static readonly string[] PinnedFileNames =
    {
        "Global.dll",
        "Converter.dll",
        "Parser.dll",
        "device/H3U.dll",
    };

    private readonly string _root;

    public InovanceReuseDoctorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "inovance_doctor_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        TryDeleteDirectory(_root);
    }

    // ==================================================================== real pinned profile

    [Fact]
    public async Task RealPinnedProfile_IsRecognised_AndFailsClosedOnVersionMismatch()
    {
        string profilePath = RepoPinnedProfilePath();
        Assert.True(File.Exists(profilePath), "Pinned profile not found at " + profilePath);

        // An install directory holding the four declared names with non-matching content stands in
        // for a different AutoShop build (this machine has 4.12.0.2 while the profile pins 4.10.2.4).
        string install = MakeInstallDir("real-pinned", withMfc: false, mutate: contents =>
        {
            foreach (var name in PinnedFileNames)
                contents[name] = Encoding.UTF8.GetBytes("different-auto-shop-build:" + name);
        });

        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profilePath);

        Assert.False(result.Success);
        Assert.Equal("native_runtime_unavailable", result.Code);
        Assert.False(result.NativeCompiled);
        Assert.False(result.OutcomeUnknown);
        Assert.Contains("Unsupported", result.Message, StringComparison.OrdinalIgnoreCase);

        var data = Data(result);
        Assert.Equal(PinnedProfileId, data.GetProperty("profile").GetString());
        Assert.Equal(PinnedProfileSha256, data.GetProperty("profileSha256").GetString());
        Assert.Equal(492L, data.GetProperty("profileLength").GetInt64());

        var evidence = data.GetProperty("profileVersionEvidence");
        Assert.Equal("h3u", evidence.GetProperty("model").GetString());
        Assert.Equal("4.10.2.4", evidence.GetProperty("vendorVersion").GetString());
        Assert.Equal("1", evidence.GetProperty("localRevision").GetString());

        // Every declared component is reported as a mismatch with both expected and actual digests.
        foreach (var name in PinnedFileNames)
        {
            Assert.Equal("mismatch", StatusOf(data, name));
        }

        var mismatches = StringArray(data, "mismatches");
        foreach (var name in PinnedFileNames)
        {
            Assert.Contains(name, mismatches);
        }

        var h3uEntry = EntryOf(data, "device/H3U.dll");
        Assert.Equal(PinnedH3uDeviceSha256, h3uEntry.GetProperty("expectedSha256").GetString());
        Assert.Equal(
            Sha256Hex(Encoding.UTF8.GetBytes("different-auto-shop-build:device/H3U.dll")),
            h3uEntry.GetProperty("actualSha256").GetString());

        // The MFC probe is skipped once the vendor set already failed (upstream semantics).
        Assert.Equal("skipped_after_vendor_mismatch", data.GetProperty("mfc").GetProperty("status").GetString());
        Assert.False(data.GetProperty("mfc").GetProperty("checked").GetBoolean());

        // Static file evidence only.
        Assert.False(data.GetProperty("available").GetBoolean());
        Assert.False(data.GetProperty("nativeCompiled").GetBoolean());
        Assert.False(data.GetProperty("ideVerified").GetBoolean());
        Assert.False(data.GetProperty("processStarted").GetBoolean());
        Assert.False(data.GetProperty("deviceContact").GetBoolean());
        Assert.True(data.GetProperty("readOnly").GetBoolean());

        // The native host is reported but never gated by this doctor.
        var host = data.GetProperty("nativeHost");
        Assert.False(host.GetProperty("gated").GetBoolean());
        Assert.False(host.GetProperty("present").GetBoolean());
    }

    [Fact]
    public async Task RealPinnedProfile_DeclaresExactlyTheRequiredComponents()
    {
        string profilePath = RepoPinnedProfilePath();
        Assert.True(File.Exists(profilePath), "Pinned profile not found at " + profilePath);

        // A byte-exact install is simulated so the parsed profile reaches the fingerprint stage:
        // the reported requiredFiles/mfc expectations must match the pinned document.
        string install = MakeInstallDir("real-pinned-required", withMfc: true);
        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profilePath);
        var data = Data(result);

        Assert.Equal(PinnedProfileId, data.GetProperty("profile").GetString());
        Assert.Equal(PinnedMfcSha256, data.GetProperty("mfcExpectedSha256").GetString());

        var required = StringArray(data, "requiredFiles");
        Assert.Equal(PinnedFileNames.Length, required.Count);
        foreach (var name in PinnedFileNames)
        {
            Assert.Contains(name, required);
        }

        // Declared entries are validated even when the digests cannot match this machine.
        var checkedFiles = data.GetProperty("checkedFiles").EnumerateArray()
            .Select(e => e.GetProperty("relativePath").GetString() ?? string.Empty)
            .ToList();
        Assert.Equal(PinnedFileNames.Length, checkedFiles.Count);
        Assert.Contains("device/H3U.dll", checkedFiles);
    }

    // ==================================================================== immutable profile pin

    [Fact]
    public async Task SyntheticMatchingInstall_IsRejectedBecauseProfileCanNotBeReplaced()
    {
        var fixture = BuildMatchingFixture("matching");
        var result = await AutoShopRuntimeDoctor.InspectAsync(fixture.InstallDir, fixture.ProfilePath);

        Assert.False(result.Success);
        Assert.Equal("profile_fingerprint_mismatch", result.Code);
        Assert.False(result.NativeCompiled);
        var data = Data(result);
        Assert.Equal(fixture.ProfileSha256, data.GetProperty("profileSha256").GetString());
        Assert.Equal(PinnedProfileSha256, data.GetProperty("pinnedProfileSha256").GetString());
        Assert.NotEqual(PinnedProfileSha256, fixture.ProfileSha256);
        Assert.False(data.GetProperty("available").GetBoolean());
    }

    [Fact]
    public async Task SyntheticMfcProfile_CannotOverridePinnedDllFingerprints()
    {
        var fixture = BuildMatchingFixture("mfc-subdir", placeMfcInVc90Folder: true);
        var result = await AutoShopRuntimeDoctor.InspectAsync(fixture.InstallDir, fixture.ProfilePath);

        Assert.False(result.Success);
        Assert.Equal("profile_fingerprint_mismatch", result.Code);
        Assert.False(Data(result).GetProperty("available").GetBoolean());
    }

    // ==================================================================== malformed profile failures


    [Fact]
    public async Task CorruptProfileJson_FailsWithoutThrowing()
    {
        string install = MakeInstallDir("corrupt-profile", withMfc: true);
        string profilePath = WriteProfile("corrupt.json", "{ \"profile\": \"h3u-4.10.2.4-local-1\", ");

        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profilePath);

        Assert.False(result.Success);
        Assert.Equal("profile_invalid_json", result.Code);
        Assert.NotEmpty(StringArray(Data(result), "diagnostics"));
    }

    [Fact]
    public async Task ProfilePathEscape_IsRejectedBeforeAnyHashIsComputed()
    {
        string install = MakeInstallDir("escape", withMfc: true);
        string outside = Path.Combine(_root, "outside.dll");
        File.WriteAllText(outside, "outside content");

        string profilePath = WriteProfile("escape.json", ProfileJson(
            "h3u-4.10.2.4-local-1",
            new Dictionary<string, string>
            {
                ["Global.dll"] = Sha256Hex(File.ReadAllBytes(Path.Combine(install, "Global.dll"))),
                ["../outside.dll"] = Sha256Hex(File.ReadAllBytes(outside)),
            },
            PinnedMfcSha256));

        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profilePath);

        Assert.False(result.Success);
        Assert.Equal("profile_path_unsafe", result.Code);
        var data = Data(result);
        Assert.Contains(StringArray(data, "profileProblems"), p => p.Contains("../outside.dll", StringComparison.Ordinal));
        Assert.False(data.TryGetProperty("checkedFiles", out _));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\kernel32.dll")]
    [InlineData(@"\\server\share\Global.dll")]
    [InlineData("Global.dll:evil")]
    [InlineData("device/./H3U.dll")]
    [InlineData("device//H3U.dll")]
    [InlineData("CON.dll")]
    public async Task UnsafeProfilePaths_AreRejected(string declaredPath)
    {
        string install = MakeInstallDir("unsafe-path", withMfc: true);
        string profilePath = WriteProfile("unsafe.json", ProfileJson(
            "h3u-4.10.2.4-local-1",
            new Dictionary<string, string> { [declaredPath] = PinnedMfcSha256 },
            PinnedMfcSha256));

        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profilePath);

        Assert.False(result.Success);
        Assert.Equal("profile_path_unsafe", result.Code);
        Assert.Contains(StringArray(Data(result), "profileProblems"), p => p.Contains(declaredPath, StringComparison.Ordinal));
    }

    [Fact]
    public async Task DuplicateDeclaredComponent_IsRejected()
    {
        string install = MakeInstallDir("duplicate", withMfc: true);
        string profilePath = WriteProfile("duplicate.json", ProfileJson(
            "h3u-4.10.2.4-local-1",
            new Dictionary<string, string>
            {
                ["Global.dll"] = PinnedMfcSha256,
                ["global.dll"] = PinnedMfcSha256,
            },
            PinnedMfcSha256));

        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profilePath);

        Assert.False(result.Success);
        Assert.Equal("profile_file_duplicate", result.Code);
    }

    [Fact]
    public async Task ProfileMissingRequiredComponent_IsRejected()
    {
        string install = MakeInstallDir("missing-required", withMfc: true);
        string profilePath = WriteProfile("missing-required.json", ProfileJson(
            "h3u-4.10.2.4-local-1",
            new Dictionary<string, string>
            {
                ["Global.dll"] = PinnedMfcSha256,
                ["Converter.dll"] = PinnedMfcSha256,
                ["Parser.dll"] = PinnedMfcSha256,
            },
            PinnedMfcSha256));

        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profilePath);

        Assert.Equal("profile_fingerprint_mismatch", result.Code);
        Assert.Equal(PinnedProfileSha256, Data(result).GetProperty("pinnedProfileSha256").GetString());
        Assert.NotEqual(PinnedProfileSha256, Data(result).GetProperty("profileSha256").GetString());
    }

    [Theory]
    [InlineData("0d908508360086234969d49d1614c2e285e708e973064bbbfde2b48ed54f0f3")]
    [InlineData("0D908508360086234969D49D1614C2E285E708E973064BBBFDE2B48ED54F0F39")]
    [InlineData("sha256:0d908508360086234969d49d1614c2e285e708e973064bbbfde2b48ed54f0f39")]
    [InlineData("")]
    public async Task MalformedDigest_IsRejected(string digest)
    {
        string install = MakeInstallDir("bad-digest", withMfc: true);
        string profilePath = WriteProfile("bad-digest.json", ProfileJson(
            "h3u-4.10.2.4-local-1",
            new Dictionary<string, string> { ["Global.dll"] = digest },
            PinnedMfcSha256));

        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profilePath);

        Assert.False(result.Success);
        Assert.Equal("profile_hash_format_invalid", result.Code);
    }

    [Theory]
    [InlineData("4.10.2.4")]
    [InlineData("h3u-4.10.2.4")]
    [InlineData("h3u-4.10.2.4-local")]
    [InlineData("h3u-4.10.2.4-local-x")]
    [InlineData("")]
    public async Task MalformedProfileIdentity_IsRejected(string identity)
    {
        string install = MakeInstallDir("bad-identity", withMfc: true);
        string profilePath = WriteProfile("bad-identity.json", ProfileJson(
            identity,
            new Dictionary<string, string> { ["Global.dll"] = PinnedMfcSha256 },
            PinnedMfcSha256));

        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profilePath);

        Assert.False(result.Success);
        Assert.Equal("profile_identity_invalid", result.Code);
    }

    [Fact]
    public async Task ForeignModelFamily_IsUnsupported()
    {
        string install = MakeInstallDir("foreign-model", withMfc: true);
        string profilePath = WriteProfile("foreign-model.json", ProfileJson(
            "h5u-4.10.2.4-local-1",
            new Dictionary<string, string> { ["Global.dll"] = PinnedMfcSha256 },
            PinnedMfcSha256));

        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profilePath);

        Assert.Equal("profile_fingerprint_mismatch", result.Code);
        Assert.False(Data(result).GetProperty("available").GetBoolean());
    }

    [Fact]
    public async Task UnknownSchemaProperty_IsRejected()
    {
        string install = MakeInstallDir("unknown-property", withMfc: true);
        string profilePath = WriteProfile("unknown-property.json", ProfileJson(
            "h3u-4.10.2.4-local-1",
            new Dictionary<string, string> { ["Global.dll"] = PinnedMfcSha256 },
            PinnedMfcSha256,
            extraJson: "\"skip_gate\": true"));

        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profilePath);

        Assert.False(result.Success);
        Assert.Equal("profile_schema_invalid", result.Code);
        Assert.Contains(StringArray(Data(result), "profileProblems"), p => p.Contains("skip_gate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ContradictoryVersionEvidence_IsRejected()
    {
        string install = MakeInstallDir("version-conflict", withMfc: true);
        string profilePath = WriteProfile("version-conflict.json", ProfileJson(
            "h3u-4.10.2.4-local-1",
            new Dictionary<string, string> { ["Global.dll"] = PinnedMfcSha256 },
            PinnedMfcSha256,
            extraJson: "\"version\": \"4.12.0.2\""));

        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profilePath);

        Assert.False(result.Success);
        Assert.Equal("profile_version_evidence_mismatch", result.Code);
    }

    [Fact]
    public async Task AgreeingOptionalVersionEvidenceOnEditedProfile_IsRejectedByPin()
    {
        var fixture = BuildMatchingFixture("agreeing-version", extraJson: "\"version\": \"9.9.9.9\", \"model\": \"h3u\"");
        var result = await AutoShopRuntimeDoctor.InspectAsync(fixture.InstallDir, fixture.ProfilePath);
        Assert.False(result.Success);
        Assert.Equal("profile_fingerprint_mismatch", result.Code);
        Assert.Equal(PinnedProfileSha256, Data(result).GetProperty("pinnedProfileSha256").GetString());

    }
    [Fact]
    public async Task JunctionInsideInstallDir_FailsClosed()
    {
        var fixture = BuildMatchingFixture("junction-inside");
        string realDevice = Path.Combine(fixture.InstallDir, "device");
        string realContent = Path.Combine(fixture.InstallDir, "device-real");
        Directory.Move(realDevice, realContent);

        if (!TryCreateJunction(realDevice, realContent))
        {
            // Junctions need NTFS; silently skip on filesystems that refuse them.
            return;
        }

        try
        {
            var result = await AutoShopRuntimeDoctor.InspectAsync(fixture.InstallDir, RepoPinnedProfilePath());

            Assert.False(result.Success);
            Assert.Equal("native_runtime_unavailable", result.Code);
            var data = Data(result);
            Assert.Equal("link", StatusOf(data, "device/H3U.dll"));
            Assert.Contains("device/H3U.dll", StringArray(data, "mismatches"));
        }
        finally
        {
            TryDeleteLink(realDevice);
        }
    }

    [Fact]
    public async Task JunctionAsInstallDir_IsRejected()
    {
        var fixture = BuildMatchingFixture("junction-root");
        string link = Path.Combine(_root, "install-link");

        if (!TryCreateJunction(link, fixture.InstallDir))
        {
            return;
        }

        try
        {
            var result = await AutoShopRuntimeDoctor.InspectAsync(link, fixture.ProfilePath);

            Assert.False(result.Success);
            Assert.Equal("install_dir_is_link", result.Code);
        }
        finally
        {
            TryDeleteLink(link);
        }
    }

    // ==================================================================== configuration / lifecycle

    [Theory]
    [InlineData("", "C:\\pinned\\profile.json")]
    [InlineData("C:\\AutoShop", "")]
    [InlineData("   ", "C:\\pinned\\profile.json")]
    public async Task UnconfiguredPaths_ReturnExplicitFailure(string installDir, string profilePath)
    {
        var result = await AutoShopRuntimeDoctor.InspectAsync(installDir, profilePath);

        Assert.False(result.Success);
        Assert.Equal("autoshop_not_configured", result.Code);
        Assert.False(Data(result).GetProperty("available").GetBoolean());
    }

    [Fact]
    public async Task MissingInstallDirectory_IsReported()
    {
        string install = Path.Combine(_root, "does-not-exist");
        string profilePath = WriteProfile("unused.json", "{}");

        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profilePath);

        Assert.False(result.Success);
        Assert.Equal("install_dir_missing", result.Code);
    }

    [Fact]
    public async Task MissingProfile_IsReported()
    {
        string install = MakeInstallDir("no-profile", withMfc: true);
        var result = await AutoShopRuntimeDoctor.InspectAsync(install, Path.Combine(_root, "absent-profile.json"));

        Assert.False(result.Success);
        Assert.Equal("profile_missing", result.Code);
    }

    [Fact]
    public async Task RelativePaths_AreRejected()
    {
        var installResult = await AutoShopRuntimeDoctor.InspectAsync("relative\\install", Path.Combine(_root, "x.json"));
        Assert.Equal("install_dir_not_absolute", installResult.Code);

        string install = MakeInstallDir("relative-profile", withMfc: true);
        var profileResult = await AutoShopRuntimeDoctor.InspectAsync(install, "profile.json");
        Assert.Equal("profile_path_not_absolute", profileResult.Code);
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        var fixture = BuildMatchingFixture("cancellation");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => AutoShopRuntimeDoctor.InspectAsync(fixture.InstallDir, fixture.ProfilePath, cts.Token));
    }

    [Fact]
    public async Task DoctorIsReadOnly_NoFileIsCreatedModifiedOrDeleted()
    {
        string install = MakeInstallDir("read-only", withMfc: true);
        string profile = RepoPinnedProfilePath();
        var before = Snapshot(install, profile);

        var result = await AutoShopRuntimeDoctor.InspectAsync(install, profile);
        Assert.False(result.Success);
        Assert.Equal("native_runtime_unavailable", result.Code);

        var after = Snapshot(install, profile);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Adapter_DelegatesToStaticDoctor()
    {
        string install = MakeInstallDir("adapter", withMfc: true);
        string profile = RepoPinnedProfilePath();
        IAutoShopRuntimeInspector inspector = new AutoShopRuntimeDoctorInspector();

        var viaAdapter = await inspector.InspectAsync(install, profile);
        var direct = await AutoShopRuntimeDoctor.InspectAsync(install, profile);

        Assert.Equal(direct.Code, viaAdapter.Code);
        Assert.Equal(direct.Success, viaAdapter.Success);
        Assert.Equal(
            Data(direct).GetProperty("profileSha256").GetString(),
            Data(viaAdapter).GetProperty("profileSha256").GetString());
    }


    // ==================================================================== fixtures / helpers

    private sealed record Fixture(string InstallDir, string ProfilePath, string ProfileSha256);

    /// <summary>
    /// Builds a synthetic install directory whose four components hash to the digests written into
    /// a synthetic profile, plus an optional MFC runtime and an informational <c>host.exe</c>.
    /// </summary>
    private Fixture BuildMatchingFixture(
        string name,
        bool withMfc = true,
        bool placeMfcInVc90Folder = false,
        string? extraJson = null)
    {
        const string profileId = "h3u-9.9.9.9-local-1";
        string install = MakeInstallDir(name, withMfc, contents =>
        {
            foreach (var file in PinnedFileNames)
                contents[file] = Encoding.UTF8.GetBytes(name + ":" + file);
        });

        if (placeMfcInVc90Folder)
        {
            // Some vendor layouts keep the MFC runtime in the side-by-side folder instead of the
            // install root; both candidates are part of the pinned search list.
            File.Delete(Path.Combine(install, "mfc90.dll"));
            Directory.CreateDirectory(Path.Combine(install, "Microsoft.VC90.MFC"));
            File.WriteAllText(
                Path.Combine(install, "Microsoft.VC90.MFC", "mfc90.dll"),
                name + ":mfc90.dll");
        }

        string mfcPath = placeMfcInVc90Folder
            ? Path.Combine(install, "Microsoft.VC90.MFC", "mfc90.dll")
            : Path.Combine(install, "mfc90.dll");

        var files = PinnedFileNames.ToDictionary(
            f => f,
            f => Sha256Hex(File.ReadAllBytes(Path.Combine(install, f.Replace('/', Path.DirectorySeparatorChar)))),
            StringComparer.Ordinal);

        string mfcSha = File.Exists(mfcPath)
            ? Sha256Hex(File.ReadAllBytes(mfcPath))
            : PinnedMfcSha256;

        string profilePath = WriteProfile(name + ".json", ProfileJson(profileId, files, mfcSha, extraJson));
        File.WriteAllText(Path.Combine(_root, "host.exe"), "synthetic native host placeholder");

        return new Fixture(install, profilePath, Sha256Hex(File.ReadAllBytes(profilePath)));
    }

    private string MakeInstallDir(string name, bool withMfc, Action<Dictionary<string, byte[]>>? mutate = null)
    {
        string install = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(install, "device"));

        var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["Global.dll"] = Encoding.UTF8.GetBytes(name + ":Global.dll"),
            ["Converter.dll"] = Encoding.UTF8.GetBytes(name + ":Converter.dll"),
            ["Parser.dll"] = Encoding.UTF8.GetBytes(name + ":Parser.dll"),
            ["device/H3U.dll"] = Encoding.UTF8.GetBytes(name + ":device/H3U.dll"),
        };

        mutate?.Invoke(contents);

        foreach (var (relative, content) in contents)
        {
            string full = Path.Combine(install, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, content);
        }

        if (withMfc)
        {
            string mfcPath = Path.Combine(install, "mfc90.dll");
            File.WriteAllBytes(mfcPath, Encoding.UTF8.GetBytes(name + ":mfc90.dll"));
        }

        return install;
    }

    private string WriteProfile(string fileName, string json)
    {
        string path = Path.Combine(_root, fileName);
        File.WriteAllText(path, json);
        return path;
    }

    private static string ProfileJson(
        string profileId,
        IReadOnlyDictionary<string, string> files,
        string mfcSha256,
        string? extraJson = null)
    {
        var builder = new StringBuilder();
        builder.Append("{\"profile\":").Append(JsonSerializer.Serialize(profileId));
        builder.Append(",\"mfc_sha256\":").Append(JsonSerializer.Serialize(mfcSha256));
        builder.Append(",\"files\":{");

        bool first = true;
        foreach (var (relative, digest) in files)
        {
            if (!first)
                builder.Append(',');
            first = false;
            builder.Append(JsonSerializer.Serialize(relative)).Append(':').Append(JsonSerializer.Serialize(digest));
        }

        builder.Append('}');
        if (!string.IsNullOrEmpty(extraJson))
            builder.Append(',').Append(extraJson);
        builder.Append('}');
        return builder.ToString();
    }

    private static JsonElement Data(ReuseResult result)
    {
        Assert.True(result.Data.HasValue, "ReuseResult.Data must carry actual/expected evidence");
        return result.Data!.Value;
    }

    private static JsonElement EntryOf(JsonElement data, string relativePath)
    {
        foreach (var entry in data.GetProperty("checkedFiles").EnumerateArray())
        {
            if (string.Equals(entry.GetProperty("relativePath").GetString(), relativePath, StringComparison.OrdinalIgnoreCase))
                return entry;
        }

        throw new Xunit.Sdk.XunitException("checkedFiles has no entry for " + relativePath);
    }

    private static string StatusOf(JsonElement data, string relativePath) =>
        EntryOf(data, relativePath).GetProperty("status").GetString() ?? string.Empty;

    private static List<string> StringArray(JsonElement data, string propertyName)
    {
        if (!data.TryGetProperty(propertyName, out var array) || array.ValueKind != JsonValueKind.Array)
            return new List<string>();

        return array.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString() ?? string.Empty)
            .ToList();
    }

    private static string Sha256Hex(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    /// <summary>
    /// Walks up from the test output directory to the repository root and returns the pinned
    /// upstream profile path (MIT AutoShop revision 3b511a9b).
    /// </summary>
    private static string RepoPinnedProfilePath()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (int depth = 0; depth < 10 && directory is not null; depth++)
        {
            string candidate = Path.Combine(
                directory.FullName,
                "tools",
                "InovanceAutoShop",
                "upstream",
                "src",
                "autoshop_mcp",
                "native",
                "profile.json");

            if (File.Exists(candidate))
                return candidate;

            directory = directory.Parent;
        }

        return Path.Combine(AppContext.BaseDirectory, "profile.json.not-found");
    }

    private static List<string> Snapshot(string installDir, string profilePath)
    {
        var entries = new List<string>();
        foreach (var file in Directory.EnumerateFiles(installDir, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            var info = new FileInfo(file);
            entries.Add($"{Path.GetRelativePath(installDir, file)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{Sha256Hex(File.ReadAllBytes(file))}");
        }

        var profileInfo = new FileInfo(profilePath);
        entries.Add($"profile|{profileInfo.Length}|{profileInfo.LastWriteTimeUtc.Ticks}|{Sha256Hex(File.ReadAllBytes(profilePath))}");
        return entries;
    }

    /// <summary>Junctions do not require elevation on NTFS; symlinks do, so tests use junctions.</summary>
    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        try
        {
            var startInfo = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using var process = Process.Start(startInfo);
            if (process is null)
                return false;

            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit(10_000);

            return process.ExitCode == 0 &&
                   Directory.Exists(linkPath) &&
                   (File.GetAttributes(linkPath) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Deletes the junction itself, never the target content.</summary>
    private static void TryDeleteLink(string linkPath)
    {
        try
        {
            if (Directory.Exists(linkPath) && (File.GetAttributes(linkPath) & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(linkPath, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort; Dispose removes the sandbox afterwards.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort cleanup.
        }
    }
}
