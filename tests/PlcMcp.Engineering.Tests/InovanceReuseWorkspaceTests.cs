using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using PlcMcp.Engineering.Inovance;

namespace PlcMcp.Engineering.Tests;

/// <summary>
/// Offline tests for the Inovance reuse working-copy, snapshot and evidence-package layer. Every test runs in
/// its own temporary sandbox; nothing here starts an IDE, a compiler, a simulator or a PLC.
/// </summary>
public sealed class InovanceReuseWorkspaceTests : IDisposable
{
    private readonly string _sandbox;
    private readonly string _workspaceRoot;
    private readonly ReuseWorkspace _workspace;

    public InovanceReuseWorkspaceTests()
    {
        _sandbox = Path.Combine(Path.GetTempPath(), "PlcMcp_ReuseWorkspace_" + Guid.NewGuid().ToString("N"));
        _workspaceRoot = Path.Combine(_sandbox, "workspace");
        Directory.CreateDirectory(_workspaceRoot);
        _workspace = new ReuseWorkspace(_workspaceRoot);
    }

    public void Dispose() => TryDeleteDirectory(_sandbox);

    // ---------------------------------------------------------------- constructor and path rules

    [Fact]
    public void Constructor_RejectsRelativeRoot()
    {
        Assert.Throws<ArgumentException>(() => new ReuseWorkspace(Path.Combine("relative", "workspace")));
    }

    [Fact]
    public void Constructor_RejectsEmptyRoot()
    {
        Assert.Throws<ArgumentException>(() => new ReuseWorkspace("   "));
    }

    [Fact]
    public void Constructor_AbsolutizesRootAndCreatesIt()
    {
        var nested = Path.Combine(_sandbox, "nested", "reuse-root");
        var workspace = new ReuseWorkspace(nested + Path.DirectorySeparatorChar);

        Assert.True(Path.IsPathFullyQualified(workspace.Root));
        Assert.Equal(Path.Combine(_sandbox, "nested", "reuse-root"), workspace.Root);
        Assert.True(Directory.Exists(workspace.Root));
        Assert.Equal(ReuseWorkspace.DefaultMaxFiles, workspace.MaxFiles);
        Assert.Equal(ReuseWorkspace.DefaultMaxTotalBytes, workspace.MaxTotalBytes);
    }

    [Fact]
    public void ResolveReadPath_AbsolutizesWorkspaceRelativePath()
    {
        WriteText("project/demo.project", "content");

        var resolved = _workspace.ResolveReadPath("project/demo.project");

        Assert.True(Path.IsPathFullyQualified(resolved));
        Assert.Equal(Path.Combine(_workspace.Root, "project", "demo.project"), resolved);
    }

    [Theory]
    [InlineData("..\\outside.txt")]
    [InlineData("project\\..\\..\\outside.txt")]
    [InlineData("../outside.txt")]
    public void ResolveReadPath_RejectsTraversal(string candidate)
    {
        Assert.Throws<UnauthorizedAccessException>(() => _workspace.ResolveReadPath(candidate));
    }

    [Fact]
    public void ResolveReadPath_RejectsAbsolutePathOutsideRoot()
    {
        var outside = Path.Combine(_sandbox, "outside.txt");
        File.WriteAllText(outside, "outside");

        Assert.Throws<UnauthorizedAccessException>(() => _workspace.ResolveReadPath(outside));
    }

    [Fact]
    public void ResolveReadPath_RejectsRootedButNotQualifiedPath()
    {
        Assert.Throws<UnauthorizedAccessException>(() => _workspace.ResolveReadPath("\\Windows\\System32"));
    }

    [Fact]
    public void ResolveReadPath_RejectsAlternateDataStream()
    {
        WriteText("project/demo.project", "content");

        var ex = Record.Exception(() => _workspace.ResolveReadPath("project/demo.project:hidden"));

        Assert.NotNull(ex);
        Assert.True(ex is UnauthorizedAccessException or ArgumentException, $"unexpected exception: {ex.GetType().Name}");
    }

    [Fact]
    public void ResolveReadPath_RejectsEmptyPath()
    {
        Assert.Throws<ArgumentException>(() => _workspace.ResolveReadPath(string.Empty));
    }

    [Fact]
    public void ResolveNewPath_ReturnsAbsolutizedPathForNewTarget()
    {
        var resolved = _workspace.ResolveNewPath("work/copy-1");

        Assert.Equal(Path.Combine(_workspace.Root, "work", "copy-1"), resolved);
        Assert.False(Directory.Exists(resolved));
    }

    [Fact]
    public void ResolveNewPath_RejectsExistingDirectory()
    {
        Directory.CreateDirectory(Path.Combine(_workspace.Root, "existing"));

        var ex = Assert.Throws<IOException>(() => _workspace.ResolveNewPath("existing"));
        Assert.Contains("already exists", ex.Message);
    }

    [Fact]
    public void ResolveNewPath_RejectsExistingFile()
    {
        WriteText("existing.zip", "x");

        Assert.Throws<IOException>(() => _workspace.ResolveNewPath("existing.zip"));
    }

    [Fact]
    public void ResolveNewPath_RejectsWorkspaceRootItself()
    {
        Assert.Throws<UnauthorizedAccessException>(() => _workspace.ResolveNewPath("."));
    }

    [Fact]
    public void ResolveNewPath_RejectsEscape()
    {
        Assert.Throws<UnauthorizedAccessException>(() => _workspace.ResolveNewPath("..\\escaped"));
    }

    // ---------------------------------------------------------------- links / reparse points

    [Fact]
    public void ResolveReadPath_RejectsJunctionInsideWorkspace()
    {
        var outsideTarget = Path.Combine(_sandbox, "outside-target");
        Directory.CreateDirectory(outsideTarget);
        File.WriteAllText(Path.Combine(outsideTarget, "secret.txt"), "secret");

        var junction = Path.Combine(_workspace.Root, "linked");
        if (!TryCreateJunction(junction, outsideTarget))
        {
            // The environment cannot create junctions (unexpected on Windows); nothing to assert.
            return;
        }

        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => _workspace.ResolveReadPath(junction));
            Assert.Throws<UnauthorizedAccessException>(() => _workspace.ResolveReadPath("linked/secret.txt"));
            Assert.Throws<UnauthorizedAccessException>(() => _workspace.ResolveNewPath("linked/new.txt"));
            Assert.Throws<UnauthorizedAccessException>(() => _workspace.ResolveReadPath("linked"));
        }
        finally
        {
            TryDeleteLink(junction);
        }
    }

    [Fact]
    public async Task CaptureDirectoryAsync_RejectsJunctionInTree()
    {
        var outsideTarget = Path.Combine(_sandbox, "outside-target");
        Directory.CreateDirectory(outsideTarget);
        File.WriteAllText(Path.Combine(outsideTarget, "secret.txt"), "secret");

        var junction = Path.Combine(_workspace.Root, "linked");
        if (!TryCreateJunction(junction, outsideTarget))
        {
            return;
        }

        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _workspace.CaptureDirectoryAsync(_workspace.Root));
        }
        finally
        {
            TryDeleteLink(junction);
        }
    }

    [Fact]
    public async Task CopyDirectoryAsync_RejectsJunctionInSource()
    {
        WriteText("source/a.txt", "a");
        var outsideTarget = Path.Combine(_sandbox, "outside-target");
        Directory.CreateDirectory(outsideTarget);
        File.WriteAllText(Path.Combine(outsideTarget, "secret.txt"), "secret");

        var junction = Path.Combine(_workspace.Root, "source", "linked");
        if (!TryCreateJunction(junction, outsideTarget))
        {
            return;
        }

        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _workspace.CopyDirectoryAsync("source", "work/copy"));
            Assert.False(Directory.Exists(Path.Combine(_workspace.Root, "work", "copy")));
        }
        finally
        {
            TryDeleteLink(junction);
        }
    }

    // ---------------------------------------------------------------- capture

    [Fact]
    public async Task CaptureDirectoryAsync_ProducesSortedRelativePathsAndStableHash()
    {
        WriteText("zeta.txt", "z");
        WriteText("alpha/inner.txt", "abc");
        WriteText("alpha/a.txt", string.Empty);

        var first = await _workspace.CaptureDirectoryAsync(_workspace.Root);
        var second = await _workspace.CaptureDirectoryAsync(_workspace.Root);

        Assert.Equal(new[] { "alpha/a.txt", "alpha/inner.txt", "zeta.txt" }, first.Files.Select(file => file.RelativePath));
        Assert.Equal(first.Sha256, second.Sha256);
        Assert.Equal(64, first.Sha256.Length);
        Assert.Equal(_workspace.Root, first.Root);
        Assert.Equal(Sha256Hex(Encoding.UTF8.GetBytes("z")), first.Files.Single(file => file.RelativePath == "zeta.txt").Sha256);
        Assert.Equal(Sha256Hex(Array.Empty<byte>()), first.Files.Single(file => file.RelativePath == "alpha/a.txt").Sha256);
        Assert.Equal(1, first.Files.Single(file => file.RelativePath == "zeta.txt").Length);
    }

    [Fact]
    public async Task CaptureDirectoryAsync_EmptyDirectoryHasDeterministicHash()
    {
        var snapshot = await _workspace.CaptureDirectoryAsync(_workspace.Root);

        Assert.Empty(snapshot.Files);
        Assert.Equal(Sha256Hex(Array.Empty<byte>()), snapshot.Sha256);
    }

    [Fact]
    public async Task CaptureDirectoryAsync_EnforcesFileLimit()
    {
        WriteText("a.txt", "a");
        WriteText("b.txt", "b");
        var limited = new ReuseWorkspace(_workspaceRoot, maxFiles: 1, maxTotalBytes: 1024 * 1024);

        var ex = await Assert.ThrowsAsync<IOException>(() => limited.CaptureDirectoryAsync(_workspace.Root));
        Assert.Contains("file limit", ex.Message);
    }

    [Fact]
    public async Task CaptureDirectoryAsync_EnforcesByteLimit()
    {
        CreateFile("big.bin", new byte[512]);
        var limited = new ReuseWorkspace(_workspaceRoot, maxFiles: 100, maxTotalBytes: 64);

        var ex = await Assert.ThrowsAsync<IOException>(() => limited.CaptureDirectoryAsync(_workspace.Root));
        Assert.Contains("byte limit", ex.Message);
    }

    [Fact]
    public async Task CaptureDirectoryAsync_RejectsMissingDirectory()
    {
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => _workspace.CaptureDirectoryAsync("missing"));
    }

    // ---------------------------------------------------------------- copy

    [Fact]
    public async Task CopyDirectoryAsync_CopiesUnknownFilesByteForByte()
    {
        var payload = new byte[512];
        new Random(7).NextBytes(payload);
        CreateFile("vendor/project.unknowncfg", payload);
        WriteText("vendor/PROJECT.project", "<project />");
        Directory.CreateDirectory(Path.Combine(_workspace.Root, "vendor", "empty"));

        var source = await _workspace.CaptureDirectoryAsync("vendor");
        var copy = await _workspace.CopyDirectoryAsync("vendor", "work/copy-1");

        Assert.NotEqual(source.Root, copy.Root);
        Assert.Equal(source.Sha256, copy.Sha256);
        Assert.Equal(source.Files.Select(file => file.RelativePath), copy.Files.Select(file => file.RelativePath));
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(copy.Root, "project.unknowncfg")));
        Assert.Equal("<project />", File.ReadAllText(Path.Combine(copy.Root, "PROJECT.project")));
        Assert.True(Directory.Exists(Path.Combine(copy.Root, "empty")));

        var sourceAfter = await _workspace.CaptureDirectoryAsync("vendor");
        Assert.Equal(source.Sha256, sourceAfter.Sha256);
    }

    [Fact]
    public async Task CopyDirectoryAsync_RejectsExistingDestination()
    {
        WriteText("vendor/a.txt", "a");
        Directory.CreateDirectory(Path.Combine(_workspace.Root, "existing"));

        var ex = await Assert.ThrowsAsync<IOException>(() => _workspace.CopyDirectoryAsync("vendor", "existing"));
        Assert.Contains("already exists", ex.Message);
    }

    [Fact]
    public async Task CopyDirectoryAsync_RejectsDestinationInsideSource()
    {
        WriteText("vendor/a.txt", "a");

        var ex = await Assert.ThrowsAsync<IOException>(() => _workspace.CopyDirectoryAsync("vendor", "vendor/inner-copy"));
        Assert.Contains("overlaps", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(_workspace.Root, "vendor", "inner-copy")));
    }

    [Fact]
    public async Task CopyDirectoryAsync_RejectsSourceEqualToDestination()
    {
        WriteText("vendor/a.txt", "a");

        await Assert.ThrowsAsync<IOException>(() => _workspace.CopyDirectoryAsync("vendor", "vendor"));
    }

    [Fact]
    public async Task CopyDirectoryAsync_RejectsMissingSource()
    {
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => _workspace.CopyDirectoryAsync("missing", "work/copy"));
    }

    [Fact]
    public async Task CopyDirectoryAsync_DetectsSourceChangeDuringCopy()
    {
        for (var index = 0; index < 1200; index++)
        {
            WriteText($"bulk/file{index:D4}.txt", new string('a', 128));
        }

        var destinationFullPath = Path.Combine(_workspace.Root, "work", "changing-copy");
        var targetFile = Path.Combine(_workspace.Root, "bulk", "file0000.txt");

        // The destination directory is created only after the source was captured, so waiting until part of
        // the tree already exists guarantees the modification lands between the pre-capture and the post-copy
        // source verification. file0000.txt is copied first, so it is no longer being read at that point.
        var modifier = Task.Run(async () =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                if (Directory.Exists(destinationFullPath) && Directory.GetFiles(destinationFullPath).Length >= 50)
                {
                    for (var attempt = 0; attempt < 500; attempt++)
                    {
                        try
                        {
                            File.WriteAllText(targetFile, "modified while the working copy was being created");
                            return true;
                        }
                        catch (IOException)
                        {
                            await Task.Delay(2).ConfigureAwait(false);
                        }
                    }

                    return false;
                }

                await Task.Delay(1).ConfigureAwait(false);
            }

            return false;
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _workspace.CopyDirectoryAsync("bulk", "work/changing-copy"));

        Assert.True(await modifier, "the source modification never happened");
        Assert.True(
            ex.Message.Contains("changed", StringComparison.Ordinal) || ex.Message.Contains("does not match", StringComparison.Ordinal),
            ex.Message);
        Assert.False(Directory.Exists(destinationFullPath));
    }

    [Fact]
    public async Task CopyDirectoryAsync_CancellationStopsCopyAndReleasesHandles()
    {
        for (var index = 0; index < 1200; index++)
        {
            WriteText($"bulk/file{index:D4}.txt", new string('b', 1024));
        }

        var destinationFullPath = Path.Combine(_workspace.Root, "work", "cancelled");
        using var cancellation = new CancellationTokenSource();

        var canceller = Task.Run(async () =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                if (Directory.Exists(destinationFullPath) && Directory.GetFiles(destinationFullPath).Length >= 5)
                {
                    await cancellation.CancelAsync().ConfigureAwait(false);
                    return true;
                }

                await Task.Delay(1).ConfigureAwait(false);
            }

            return false;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _workspace.CopyDirectoryAsync("bulk", "work/cancelled", cancellation.Token));

        Assert.True(await canceller, "the copy finished before it could be cancelled");
        Assert.False(Directory.Exists(destinationFullPath));

        // A leaked handle would still hold the file; an exclusive open proves the IO was released.
        using var handle = new FileStream(
            Path.Combine(_workspace.Root, "bulk", "file0000.txt"),
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);
        Assert.True(handle.Length > 0);
    }

    [Fact]
    public async Task CopyDirectoryAsync_PreCancelledTokenWritesNothing()
    {
        WriteText("vendor/a.txt", "a");
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _workspace.CopyDirectoryAsync("vendor", "work/cancelled", cancellation.Token));
        Assert.False(Directory.Exists(Path.Combine(_workspace.Root, "work", "cancelled")));
    }

    // ---------------------------------------------------------------- verification

    [Fact]
    public async Task VerifyAsync_PassesForUnchangedDirectory()
    {
        WriteText("project/a.project", "a");
        WriteText("project/sub/b.xml", "b");
        var snapshot = await _workspace.CaptureDirectoryAsync("project");

        await _workspace.VerifyAsync(snapshot);
    }

    [Fact]
    public async Task VerifyAsync_DetectsContentChange()
    {
        WriteText("project/a.project", "a");
        var snapshot = await _workspace.CaptureDirectoryAsync("project");

        File.WriteAllText(Path.Combine(_workspace.Root, "project", "a.project"), "b");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _workspace.VerifyAsync(snapshot));
        Assert.Contains("content changed", ex.Message);
    }

    [Fact]
    public async Task VerifyAsync_DetectsAddedAndRemovedFiles()
    {
        WriteText("project/a.project", "a");
        var snapshot = await _workspace.CaptureDirectoryAsync("project");

        WriteText("project/added.xml", "x");
        var added = await Assert.ThrowsAsync<InvalidOperationException>(() => _workspace.VerifyAsync(snapshot));
        Assert.Contains("added", added.Message);

        File.Delete(Path.Combine(_workspace.Root, "project", "added.xml"));
        File.Delete(Path.Combine(_workspace.Root, "project", "a.project"));
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => _workspace.VerifyAsync(snapshot));
        Assert.Contains("missing", missing.Message);
    }

    [Fact]
    public async Task VerifyAsync_RejectsTamperedSnapshotRecord()
    {
        WriteText("project/a.project", "a");
        var snapshot = await _workspace.CaptureDirectoryAsync("project");
        var tampered = snapshot with { Sha256 = new string('0', 64) };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _workspace.VerifyAsync(tampered));
        Assert.Contains("internally inconsistent", ex.Message);
    }

    [Fact]
    public async Task VerifyAsync_RejectsSnapshotOutsideWorkspace()
    {
        var outside = Path.Combine(_sandbox, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "a.txt"), "a");

        // A consistent snapshot taken with a wider root still must not be verified against this workspace.
        var widerWorkspace = new ReuseWorkspace(_sandbox);
        var outsideSnapshot = await widerWorkspace.CaptureDirectoryAsync(outside);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => _workspace.VerifyAsync(outsideSnapshot));
    }

    // ---------------------------------------------------------------- evidence package

    [Fact]
    public async Task EvidencePackage_ExportAsync_ProducesSelfVerifyingArchive()
    {
        WriteText("proj/PROJECT.project", "<project />");
        CreateFile("proj/unknown.bin", new byte[] { 1, 2, 3, 4, 5 });
        WriteText("proj/native_compile_success.txt", "a file name is not build evidence");

        var result = await EvidencePackage.ExportAsync(
            _workspace,
            "proj",
            "evidence/proj-evidence.zip",
            "autoshop-h3u",
            "project_export");

        Assert.True(result.ArchiveVerified);
        Assert.False(result.NativeCompiled);
        Assert.False(result.BuildVerified);
        Assert.Equal(Path.Combine(_workspace.Root, "evidence", "proj-evidence.zip"), result.ArchivePath);
        Assert.True(File.Exists(result.ArchivePath));
        Assert.Equal(3, result.Source.Files.Count);
        Assert.Equal(Sha256Hex(File.ReadAllBytes(result.ArchivePath)), result.ArchiveSha256);
        Assert.Equal(new FileInfo(result.ArchivePath).Length, result.ArchiveLength);

        Assert.Contains("\"nativeCompiled\": false", result.ManifestJson);
        Assert.Contains("\"buildVerified\": false", result.ManifestJson);
        Assert.Contains("\"verificationStatus\": \"unverified\"", result.ManifestJson);
        Assert.Contains("\"nativeCompiled\": false", result.MetadataJson);
        Assert.Contains("\"buildVerified\": false", result.MetadataJson);
        Assert.Contains("\"manifestSha256\"", result.MetadataJson);
        Assert.Contains("\"sourceRelativePath\": \"proj\"", result.ManifestJson);

        using var archive = ZipFile.OpenRead(result.ArchivePath);
        var names = archive.Entries.Select(entry => entry.FullName).OrderBy(name => name, StringComparer.Ordinal).ToList();
        Assert.Equal(
            new[] { "files/PROJECT.project", "files/native_compile_success.txt", "files/unknown.bin", "manifest.json", "metadata.json" },
            names);
        Assert.Equal(names.Count, result.Entries.Count);
    }

    [Fact]
    public async Task EvidencePackage_ExportAsync_ManifestHashesMatchArchivedBytes()
    {
        CreateFile("proj/payload.bin", new byte[] { 9, 8, 7, 6 });

        var result = await EvidencePackage.ExportAsync(
            _workspace,
            "proj",
            "evidence/proj.zip",
            "inoproshop",
            "export");

        using var archive = ZipFile.OpenRead(result.ArchivePath);
        var manifestEntry = archive.GetEntry(EvidencePackage.ManifestEntryName);
        Assert.NotNull(manifestEntry);
        using var reader = new StreamReader(manifestEntry!.Open(), Encoding.UTF8);
        var manifestJson = reader.ReadToEnd();
        Assert.Contains(result.Source.Sha256, manifestJson);
        Assert.Contains("payload.bin", manifestJson);
        Assert.Contains(Sha256Hex(new byte[] { 9, 8, 7, 6 }), manifestJson);
    }

    [Fact]
    public async Task EvidencePackage_ExportAsync_RejectsExistingArchive()
    {
        WriteText("proj/a.txt", "a");
        WriteText("evidence/existing.zip", "not a zip");

        var ex = await Assert.ThrowsAsync<IOException>(() => EvidencePackage.ExportAsync(
            _workspace,
            "proj",
            "evidence/existing.zip",
            "inoproshop",
            "export"));
        Assert.Contains("already exists", ex.Message);
    }

    [Fact]
    public async Task EvidencePackage_ExportAsync_RejectsDestinationInsideSource()
    {
        WriteText("proj/a.txt", "a");

        var ex = await Assert.ThrowsAsync<IOException>(() => EvidencePackage.ExportAsync(
            _workspace,
            "proj",
            "proj/evidence.zip",
            "inoproshop",
            "export"));
        Assert.Contains("overlaps", ex.Message);
    }

    [Fact]
    public async Task EvidencePackage_ExportAsync_RejectsDestinationOutsideWorkspace()
    {
        WriteText("proj/a.txt", "a");
        var outside = Path.Combine(_sandbox, "outside.zip");

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => EvidencePackage.ExportAsync(
            _workspace,
            "proj",
            outside,
            "inoproshop",
            "export"));
        Assert.False(File.Exists(outside));
    }

    [Fact]
    public async Task EvidencePackage_ExportAsync_RequiresZipExtension()
    {
        WriteText("proj/a.txt", "a");

        await Assert.ThrowsAsync<ArgumentException>(() => EvidencePackage.ExportAsync(
            _workspace,
            "proj",
            "evidence/proj.package",
            "inoproshop",
            "export"));
    }

    [Fact]
    public async Task EvidencePackage_ExportAsync_RequiresBackendAndOperation()
    {
        WriteText("proj/a.txt", "a");

        await Assert.ThrowsAsync<ArgumentException>(() => EvidencePackage.ExportAsync(
            _workspace,
            "proj",
            "evidence/proj.zip",
            " ",
            "export"));

        await Assert.ThrowsAsync<ArgumentException>(() => EvidencePackage.ExportAsync(
            _workspace,
            "proj",
            "evidence/proj.zip",
            "inoproshop",
            " "));
    }

    [Fact]
    public async Task EvidencePackage_ExportAsync_RejectsMissingSource()
    {
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => EvidencePackage.ExportAsync(
            _workspace,
            "missing",
            "evidence/proj.zip",
            "inoproshop",
            "export"));
    }

    [Fact]
    public async Task EvidencePackage_ExportAsync_CancellationLeavesNoPartialArchive()
    {
        for (var index = 0; index < 600; index++)
        {
            WriteText($"proj/file{index:D4}.txt", new string('c', 1024));
        }

        var evidenceDirectory = Path.Combine(_workspace.Root, "evidence");
        var archiveFullPath = Path.Combine(evidenceDirectory, "cancelled.zip");
        using var cancellation = new CancellationTokenSource();

        var canceller = Task.Run(async () =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                if (Directory.Exists(evidenceDirectory) && Directory.GetFiles(evidenceDirectory).Length > 0)
                {
                    await cancellation.CancelAsync().ConfigureAwait(false);
                    return true;
                }

                await Task.Delay(1).ConfigureAwait(false);
            }

            return false;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => EvidencePackage.ExportAsync(
            _workspace,
            "proj",
            "evidence/cancelled.zip",
            "inoproshop",
            "export",
            null,
            cancellation.Token));

        Assert.True(await canceller, "the export finished before it could be cancelled");
        Assert.False(File.Exists(archiveFullPath));
        if (Directory.Exists(evidenceDirectory))
        {
            Assert.Empty(Directory.GetFiles(evidenceDirectory));
        }
    }

    [Fact]
    public async Task EvidencePackage_ExportAsync_PackagedSnapshotStaysVerifiable()
    {
        WriteText("proj/a.txt", "a");

        var result = await EvidencePackage.ExportAsync(
            _workspace,
            "proj",
            "evidence/proj.zip",
            "autoshop-h3u",
            "project_export");

        await _workspace.VerifyAsync(result.Source);

        File.WriteAllText(Path.Combine(_workspace.Root, "proj", "a.txt"), "changed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => _workspace.VerifyAsync(result.Source));
    }

    // ---------------------------------------------------------------- helpers

    private void WriteText(string relativePath, string content) =>
        CreateFile(relativePath, Encoding.UTF8.GetBytes(content));

    private void CreateFile(string relativePath, byte[] content)
    {
        var fullPath = Path.Combine(_workspaceRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        File.WriteAllBytes(fullPath, content);
    }

    private static string Sha256Hex(byte[] content) => Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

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
                CreateNoWindow = true
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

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
            if (Directory.Exists(linkPath))
            {
                Directory.Delete(linkPath, recursive: false);
            }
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
            if (!Directory.Exists(path))
            {
                return;
            }

            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(path, "*", SearchOption.AllDirectories);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                entries = Array.Empty<string>();
            }

            foreach (var entry in entries)
            {
                try
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
                    }

                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            Directory.Delete(entry, recursive: false);
                        }
                        else
                        {
                            File.Delete(entry);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best effort.
                }
            }

            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort cleanup; a leftover sandbox directory does not fail the test.
        }
    }
}
