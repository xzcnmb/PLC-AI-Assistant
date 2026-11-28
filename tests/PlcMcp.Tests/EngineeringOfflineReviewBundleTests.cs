using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PlcMcp.Contracts.Models;
using PlcMcp.Engineering.Domain;
using PlcMcp.Server.Governance;

namespace PlcMcp.Tests;

public sealed class EngineeringOfflineReviewBundleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "plcmcp_review_" + Guid.NewGuid().ToString("N"));
    private readonly EngineeringProjectArtifactStore _store;
    private readonly EngineeringProject _project = new()
    {
        ProjectId = "review-project",
        Name = "Offline review",
        Requirements = [new() { Id = "R1" }, new() { Id = "R2", UnresolvedQuestions = ["Confirm reset"] }],
        Variables =
        [
            new() { Symbol = "Start", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Input, SourceRequirementIds = ["R1"] },
            new() { Symbol = "Run", DataType = PlcDataType.Bool, Direction = EngineeringVariableDirection.Output, Address = "%QX0.0" },
            new() { Symbol = "Internal", DataType = PlcDataType.Bool }
        ]
    };

    public EngineeringOfflineReviewBundleTests()
    {
        _store = new(_root);
        _store.SaveProject(_project);
    }

    [Fact]
    public void Export_RealZipContainsOnlySelectedArtifactsAndVerifiableHashes()
    {
        StoredEngineeringArtifact ir = _store.SaveGeneratedArtifact(_project, "ladder",
            "{\"schemaVersion\":\"1.0\",\"programId\":\"p\",\"networks\":[{\"id\":\"n\",\"nodes\":[{\"id\":\"c\",\"sourceRequirementIds\":[\"R1\"]}]}]}");
        StoredEngineeringArtifact st = _store.SaveGeneratedArtifact(_project, "st", "Run := Start;");
        StoredEngineeringArtifact svg = _store.SaveSimulationPreview(_project.ProjectId, "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        StoredEngineeringArtifact level0 = _store.SaveSimulationResult(_project.ProjectId,
            "{\"scenarioId\":\"level0-structural-validation\",\"passed\":true,\"scanCount\":0}");
        StoredEngineeringArtifact level1 = _store.SaveSimulationReport(_project.ProjectId, "json",
            "{\"simulationLevel\":1,\"summary\":{\"passed\":false}}");
        StoredEngineeringArtifact ignored = _store.SaveSimulationReport(_project.ProjectId, "html", "<html>not selected</html>");
        File.WriteAllText(Path.Combine(_root, "private.txt"), "must never enter ZIP");

        EngineeringOfflineReviewBundle result = Exporter().Export(_project.ProjectId,
            [ir.ArtifactId, st.ArtifactId, svg.ArtifactId, level0.ArtifactId, level1.ArtifactId]);

        Assert.Equal(Hash(result.ZipBytes), result.Sha256);
        using var zip = Open(result);
        Assert.Equal(7, zip.Entries.Count);
        byte[] manifestBytes = Read(zip.GetEntry("manifest.json")!);
        Assert.Equal(Hash(manifestBytes), result.ManifestSha256);
        using var manifest = JsonDocument.Parse(manifestBytes);
        JsonElement m = manifest.RootElement;
        Assert.False(m.GetProperty("isVendorNativePackage").GetBoolean());
        Assert.False(m.GetProperty("containsVendorExecutablePackage").GetBoolean());
        Assert.Equal("not_run", m.GetProperty("vendorCompile").GetString());
        Assert.Equal("pending", m.GetProperty("reviewStatus").GetString());
        Assert.Equal("not_verified", m.GetProperty("approvalStatus").GetString());
        Assert.Contains("not a vendor", m.GetProperty("disclaimer").GetString()!);
        foreach (JsonElement artifact in m.GetProperty("artifacts").EnumerateArray())
        {
            string name = artifact.GetProperty("entryName").GetString()!;
            byte[] bytes = Read(zip.GetEntry(name)!);
            Assert.Equal(bytes.LongLength, artifact.GetProperty("size").GetInt64());
            Assert.Equal(Hash(bytes), artifact.GetProperty("sha256").GetString());
            Assert.DoesNotContain("..", name);
            Assert.DoesNotContain('\\', name);
        }
        Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains(ignored.ArtifactId) || e.FullName.Contains("private"));
        Assert.Contains(m.GetProperty("testResults").EnumerateArray(), e => e.GetProperty("simulationLevel").GetInt32() == 0);
        Assert.Contains(m.GetProperty("testResults").EnumerateArray(), e => e.GetProperty("simulationLevel").GetInt32() == 1 && e.GetProperty("reportedStatus").GetString() == "failed");
        JsonElement coverage = m.GetProperty("requirementCoverage")[0];
        Assert.Equal("R1", coverage.GetProperty("requirementId").GetString());
        Assert.NotEmpty(coverage.GetProperty("modelReferences").EnumerateArray());
        Assert.Single(coverage.GetProperty("ladderArtifactIds").EnumerateArray());
        Assert.Equal("not_verified", coverage.GetProperty("testCoverage").GetString());
        Assert.Equal("Start", m.GetProperty("unconfirmedAddresses")[0].GetString());
    }

    [Fact]
    public void Export_ProjectOnlyIncludesWarningsWithoutInventingEvidence()
    {
        EngineeringOfflineReviewBundle result = Exporter().Export(_project.ProjectId, []);
        using var zip = Open(result);
        Assert.Equal(2, zip.Entries.Count);
        using var manifest = JsonDocument.Parse(Read(zip.GetEntry("manifest.json")!));
        JsonElement m = manifest.RootElement;
        string[] codes = m.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("code").GetString()!).ToArray();
        Assert.Contains("W_ADDRESS_UNCONFIRMED", codes);
        Assert.Contains("W_REQUIREMENT_UNCOVERED", codes);
        Assert.Contains("W_REQUIREMENT_QUESTIONS", codes);
        Assert.Contains("W_TEST_COVERAGE_UNVERIFIED", codes);
        Assert.Contains("W_LEVEL0_EVIDENCE_MISSING", codes);
        Assert.Contains("W_LEVEL1_EVIDENCE_MISSING", codes);
        Assert.Contains("W_ARTIFACT_KIND_MISSING", codes);
        Assert.Empty(m.GetProperty("testResults").EnumerateArray());
        Assert.Equal("not_verified", m.GetProperty("assignedAddressVerification").GetString());
    }

    [Theory]
    [InlineData("../private.txt")]
    [InlineData("..\\private.txt")]
    [InlineData("C:\\private.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("generated-st-file:stream")]
    [InlineData("missing")]
    public void Export_RejectsPathsAndUnknownIds(string id)
        => Assert.Throws<EngineeringOfflineReviewBundleException>(() => Exporter().Export(_project.ProjectId, [id]));

    [Fact]
    public void Export_RejectsIdsFromAnotherProject()
    {
        var other = new EngineeringProject { ProjectId = "other", Name = "Other" };
        _store.SaveProject(other);
        StoredEngineeringArtifact artifact = _store.SaveGeneratedArtifact(other, "st", "OnlyOther := TRUE;");
        AssertCode("E_BUNDLE_ARTIFACT_NOT_FOUND", () => Exporter().Export(_project.ProjectId, [artifact.ArtifactId]));
    }

    [Fact]
    public void Export_RejectsDuplicateAndCaseCollidingIds()
    {
        StoredEngineeringArtifact st = _store.SaveGeneratedArtifact(_project, "st", "Run := Start;");
        AssertCode("E_BUNDLE_DUPLICATE", () => Exporter().Export(_project.ProjectId, [st.ArtifactId, st.ArtifactId]));
        AssertCode("E_BUNDLE_DUPLICATE", () => Exporter().Export(_project.ProjectId, [st.ArtifactId, st.ArtifactId.ToUpperInvariant()]));
    }

    [Fact]
    public void Export_ExplicitSourceIdDoesNotDuplicateAutomaticSourceEntry()
    {
        string id = _store.GetArtifacts(_project.ProjectId).Single().ArtifactId;
        using var zip = Open(Exporter().Export(_project.ProjectId, [id]));
        Assert.Equal(2, zip.Entries.Count);
    }

    [Fact]
    public void Export_RejectsTamperedContent()
    {
        StoredEngineeringArtifact st = _store.SaveGeneratedArtifact(_project, "st", "Run := Start;");
        File.WriteAllText(StoredPath(st), "tampered");
        Assert.Throws<EngineeringProjectStoreException>(() => Exporter().Export(_project.ProjectId, [st.ArtifactId]));
    }

    [Fact]
    public void Export_RejectsMismatchedConfiguredRoot()
    {
        string other = Path.Combine(_root, "other");
        Directory.CreateDirectory(other);
        Assert.ThrowsAny<Exception>(() => new EngineeringOfflineReviewBundleExporter(_store, other).Export(_project.ProjectId, []));
    }

    [Fact]
    public void Export_RejectsMissingProjectAndInvalidProjectId()
    {
        AssertCode("E_BUNDLE_PROJECT_NOT_FOUND", () => Exporter().Export("missing", []));
        Assert.Throws<ArgumentException>(() => Exporter().Export("", []));
        Assert.Throws<ArgumentException>(() => Exporter().Export(new string('x', 129), []));
    }

    [Fact]
    public void Export_EnforcesEachBudgetAndHonorsCancellation()
    {
        StoredEngineeringArtifact st = _store.SaveGeneratedArtifact(_project, "st", new string('x', 4096));
        AssertCode("E_BUNDLE_COUNT", () => Exporter(new(MaxArtifacts: 1)).Export(_project.ProjectId, [st.ArtifactId]));
        AssertCode("E_BUNDLE_SIZE", () => Exporter(new(MaxArtifactBytes: 1024)).Export(_project.ProjectId, [st.ArtifactId]));
        AssertCode("E_BUNDLE_SIZE", () => Exporter(new(MaxTotalBytes: 4096)).Export(_project.ProjectId, [st.ArtifactId]));
        AssertCode("E_BUNDLE_SIZE", () => Exporter(new(MaxManifestBytes: 32)).Export(_project.ProjectId, []));
        AssertCode("E_BUNDLE_SIZE", () => Exporter(new(MaxZipBytes: 100)).Export(_project.ProjectId, []));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => Exporter().Export(_project.ProjectId, [], cts.Token));
    }

    [Fact]
    public void Export_RejectsMalformedStructuredEvidenceWithoutClaimingSuccess()
    {
        StoredEngineeringArtifact ir = _store.SaveGeneratedArtifact(_project, "ladder", "not JSON");
        AssertCode("E_BUNDLE_CONTENT", () => Exporter().Export(_project.ProjectId, [ir.ArtifactId]));
    }

    [Fact]
    public void Export_UnknownFilesAreNeverBundledAndUnknownGeneratedKindsFailClosed()
    {
        StoredEngineeringArtifact source = _store.GetArtifacts(_project.ProjectId).Single();
        string directory = Path.Combine(Path.GetDirectoryName(StoredPath(source))!, "artifacts");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "payload.exe"), "not allowed");
        using (var zip = Open(Exporter().Export(_project.ProjectId, [])))
            Assert.DoesNotContain(zip.Entries, e => e.FullName.EndsWith(".exe"));
        File.WriteAllText(Path.Combine(directory, "generated-native.exe"), "not allowed");
        Assert.Throws<EngineeringProjectStoreException>(() => Exporter().Export(_project.ProjectId, []));
    }

    [Fact]
    public void Export_IsDeterministicAndLeavesSourcesUntouched()
    {
        string path = StoredPath(_store.GetArtifacts(_project.ProjectId).Single());
        byte[] before = File.ReadAllBytes(path);
        DateTime modified = File.GetLastWriteTimeUtc(path);
        EngineeringOfflineReviewBundle first = Exporter().Export(_project.ProjectId, []);
        EngineeringOfflineReviewBundle second = Exporter().Export(_project.ProjectId, []);
        Assert.Equal(first.ZipBytes, second.ZipBytes);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public void Export_ExistingReviewZipIsExcludedAndRepeatedExportIsIdentical()
    {
        StoredEngineeringArtifact st = _store.SaveGeneratedArtifact(_project, "st", "Run := Start;");
        EngineeringOfflineReviewBundle first = Exporter().Export(_project.ProjectId, [st.ArtifactId]);
        string priorId = "offline-review-bundle-" + first.Sha256;
        string priorPath = Path.Combine(Path.GetDirectoryName(StoredPath(st))!, priorId + ".zip");
        File.WriteAllBytes(priorPath, first.ZipBytes);

        // A previous archive can exceed the per-source-file budget while all selected sources fit.
        using (var zip = new MemoryStream())
        {
            byte[] bytes = new byte[16384];
            new Random(12345).NextBytes(bytes);
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            using (Stream entry = archive.CreateEntry("previous-evidence.bin", CompressionLevel.NoCompression).Open())
                entry.Write(bytes);
            byte[] largePrior = zip.ToArray();
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(priorPath)!, "offline-review-bundle-" + Hash(largePrior) + ".zip"), largePrior);
        }

        EngineeringOfflineReviewBundle repeated = Exporter(new(MaxArtifactBytes: 8192)).Export(_project.ProjectId, [st.ArtifactId]);
        Assert.Equal(first.ZipBytes, repeated.ZipBytes);
        using var result = Open(repeated);
        Assert.Equal(3, result.Entries.Count);
        Assert.DoesNotContain(result.Entries, entry => entry.FullName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
        using var manifest = JsonDocument.Parse(Read(result.GetEntry("manifest.json")!));
        Assert.DoesNotContain(manifest.RootElement.GetProperty("artifacts").EnumerateArray(),
            artifact => artifact.GetProperty("kind").GetString() == "offline-review-bundle-zip");
        AssertCode("E_BUNDLE_ARTIFACT_KIND", () => Exporter().Export(_project.ProjectId, [priorId]));
    }

    [Theory]
    [InlineData("offline-review-bundle-")]
    [InlineData("offline-review-bundle-0123456789abcdef")]
    [InlineData("OFFLINE-REVIEW-BUNDLE-0123456789ABCDEF")]
    public void Export_ExplicitReviewZipIdIsRejectedBeforeCatalogRead(string id)
        => AssertCode("E_BUNDLE_ARTIFACT_KIND", () => Exporter().Export(_project.ProjectId, [id]));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Export_PriorZipBytesAreNeverReadEvenWhenLockedCorruptOrOversized(bool oversized)
    {
        EngineeringOfflineReviewBundle expected = Exporter().Export(_project.ProjectId, []);
        string sourcePath = StoredPath(_store.GetArtifacts(_project.ProjectId, includeReviewBundles: false).Single());
        string directory = Path.Combine(Path.GetDirectoryName(sourcePath)!, "artifacts");
        Directory.CreateDirectory(directory);
        string id = "offline-review-bundle-" + new string('a', 64);
        string path = Path.Combine(directory, id + ".zip");
        using var inaccessibleZip = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        inaccessibleZip.Write(Encoding.UTF8.GetBytes("not a valid ZIP or matching hash"));
        if (oversized) inaccessibleZip.SetLength(EngineeringProjectArtifactStore.MaxReviewBundleBytes + 1L);
        inaccessibleZip.Flush();

        EngineeringOfflineReviewBundle actual = Exporter(new(MaxArtifactBytes: 8192)).Export(_project.ProjectId, []);
        Assert.Equal(expected.ZipBytes, actual.ZipBytes);
        AssertCode("E_BUNDLE_ARTIFACT_KIND", () => Exporter().Export(_project.ProjectId, [id]));
    }

    [Fact]
    public void Constructor_RejectsBudgetsAboveHardCeilings()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Exporter(new(MaxArtifacts: 257)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Exporter(new(MaxArtifactBytes: int.MaxValue)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Exporter(new(MaxTotalBytes: int.MaxValue)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Exporter(new(MaxManifestBytes: int.MaxValue)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Exporter(new(MaxZipBytes: int.MaxValue)));
    }

    [Fact]
    public void Export_UnknownReportFieldTypesDoNotInventPassingEvidence()
    {
        StoredEngineeringArtifact report = _store.SaveSimulationReport(_project.ProjectId, "json",
            "{\"simulationLevel\":\"1\",\"summary\":{\"passed\":\"true\"}}");
        using var zip = Open(Exporter().Export(_project.ProjectId, [report.ArtifactId]));
        using var manifest = JsonDocument.Parse(Read(zip.GetEntry("manifest.json")!));
        JsonElement evidence = manifest.RootElement.GetProperty("testResults")[0];
        Assert.Equal(JsonValueKind.Null, evidence.GetProperty("simulationLevel").ValueKind);
        Assert.Equal("unknown", evidence.GetProperty("reportedStatus").GetString());
    }

    [Fact]
    public void Export_RejectsOversizedCatalogBeforeStoreReadsUnselectedArtifact()
    {
        StoredEngineeringArtifact st = _store.SaveGeneratedArtifact(_project, "st", "Run := Start;");
        using (var stream = new FileStream(StoredPath(st), FileMode.Open, FileAccess.Write))
            stream.SetLength(EngineeringProjectArtifactStore.MaxReportBytes + 1L);
        AssertCode("E_BUNDLE_SIZE", () => Exporter().Export(_project.ProjectId, []));
    }

    [Fact]
    public void Export_RejectsOverfullArtifactDirectoryBeforeEnumerationByStore()
    {
        string directory = Path.Combine(Path.GetDirectoryName(StoredPath(_store.GetArtifacts(_project.ProjectId).Single()))!, "artifacts");
        Directory.CreateDirectory(directory);
        for (int i = 0; i < EngineeringProjectArtifactStore.MaxStoredArtifactsPerProject; i++)
            File.WriteAllText(Path.Combine(directory, "ignored-" + i), "x");
        AssertCode("E_BUNDLE_COUNT", () => Exporter().Export(_project.ProjectId, []));
    }

    [Fact]
    public void Export_RejectsLinkedProjectDirectoryAndConfiguredRoot()
    {
        string projectDirectory = Path.GetDirectoryName(StoredPath(_store.GetArtifacts(_project.ProjectId).Single()))!;
        string moved = Path.Combine(_root, "moved-project");
        Directory.Move(projectDirectory, moved);
        CreateDirectoryLink(projectDirectory, moved);
        try { AssertCode("E_BUNDLE_PATH", () => Exporter().Export(_project.ProjectId, [])); }
        finally { Directory.Delete(projectDirectory); }

        string linkedRoot = Path.Combine(_root, "root-link");
        CreateDirectoryLink(linkedRoot, moved);
        try { AssertCode("E_BUNDLE_PATH", () => new EngineeringOfflineReviewBundleExporter(_store, linkedRoot)); }
        finally { Directory.Delete(linkedRoot); }
    }

    // NTFS junctions need no symlink privilege; this stays in-process and never invokes a shell.
    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        Directory.CreateDirectory(link);
        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = CreateFile(link, 0x40000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("Cannot open test junction directory.", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
        byte[] substitute = Encoding.Unicode.GetBytes("\\??\\" + Path.GetFullPath(target));
        byte[] display = Encoding.Unicode.GetBytes(Path.GetFullPath(target));
        byte[] buffer = new byte[16 + substitute.Length + 2 + display.Length + 2];
        BitConverter.GetBytes(0xA0000003u).CopyTo(buffer, 0);
        BitConverter.GetBytes((ushort)(buffer.Length - 8)).CopyTo(buffer, 4);
        BitConverter.GetBytes((ushort)substitute.Length).CopyTo(buffer, 10);
        BitConverter.GetBytes((ushort)(substitute.Length + 2)).CopyTo(buffer, 12);
        BitConverter.GetBytes((ushort)display.Length).CopyTo(buffer, 14);
        substitute.CopyTo(buffer, 16);
        display.CopyTo(buffer, 16 + substitute.Length + 2);
        if (!DeviceIoControl(handle, 0x000900A4, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new IOException("Cannot create test junction.", Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint code, byte[] input, int inputSize,
        IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    private EngineeringOfflineReviewBundleExporter Exporter(EngineeringOfflineReviewBundleOptions? options = null) => new(_store, _root, options);
    private string StoredPath(StoredEngineeringArtifact artifact) => Path.Combine(_root, artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar));
    private static ZipArchive Open(EngineeringOfflineReviewBundle bundle) => new(new MemoryStream(bundle.ZipBytes), ZipArchiveMode.Read);
    private static byte[] Read(ZipArchiveEntry entry)
    {
        using Stream input = entry.Open();
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static void AssertCode(string code, Action action) => Assert.Equal(code, Assert.Throws<EngineeringOfflineReviewBundleException>(action).Code);
    public void Dispose() => Directory.Delete(_root, recursive: true);
}
