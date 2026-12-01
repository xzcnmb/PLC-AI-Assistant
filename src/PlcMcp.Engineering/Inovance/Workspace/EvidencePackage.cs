using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// On-disk <c>manifest.json</c> schema of an exported evidence package. The document lists every packaged file
/// with its relative path, length and SHA-256 plus the deterministic directory digest. It always states
/// <c>nativeCompiled=false</c> and <c>buildVerified=false</c>; file names are never treated as build evidence.
/// </summary>
public sealed record ReuseEvidenceManifestDocument(
    string SchemaVersion,
    string Backend,
    string Operation,
    string SourceRelativePath,
    string DirectorySha256,
    int FileCount,
    long TotalBytes,
    bool NativeCompiled,
    bool BuildVerified,
    string VerificationStatus,
    IReadOnlyList<string> Limitations,
    IReadOnlyList<ReuseFileEntry> Files);

/// <summary>
/// On-disk <c>metadata.json</c> schema of an exported evidence package. It identifies the package and binds the
/// packaged manifest through <see cref="ManifestSha256"/>; it never claims a compiled or verified build.
/// </summary>
public sealed record ReuseEvidenceMetadataDocument(
    string SchemaVersion,
    string PackageId,
    string GeneratedAtUtc,
    string Backend,
    string Operation,
    string SourceRelativePath,
    string ManifestEntry,
    string ManifestSha256,
    string FileEntryPrefix,
    int FileCount,
    long TotalBytes,
    int MaxFiles,
    long MaxTotalBytes,
    bool NativeCompiled,
    bool BuildVerified,
    string VerificationStatus,
    string Tool,
    string ToolVersion,
    IReadOnlyDictionary<string, string>? CallerMetadata);

/// <summary>
/// Outcome of <see cref="EvidencePackage.ExportAsync"/>. <see cref="ArchiveVerified"/> only means the archive
/// was re-read and its bytes match the packaged manifest; it never means a project was compiled or accepted
/// by an IDE.
/// </summary>
public sealed record ReuseEvidencePackageResult(
    string ArchivePath,
    long ArchiveLength,
    string ArchiveSha256,
    string SourcePath,
    ReuseDirectorySnapshot Source,
    string ManifestJson,
    string MetadataJson,
    IReadOnlyList<ReuseArtifact> Entries,
    bool ArchiveVerified,
    bool NativeCompiled,
    bool BuildVerified);

/// <summary>
/// Exports a captured working copy into a single verifiable ZIP that carries an explicit manifest and
/// metadata document. The archive is written to a temporary sibling file, re-read and compared against the
/// manifest, then moved onto a destination that must be new and outside the source directory. Nothing here
/// runs an IDE, a compiler or a device, so the manifest always states <c>nativeCompiled=false</c> and
/// <c>buildVerified=false</c>.
/// </summary>
public static class EvidencePackage
{
    public const string SchemaVersion = "inovance-reuse-evidence/1";
    public const string ManifestEntryName = "manifest.json";
    public const string MetadataEntryName = "metadata.json";
    public const string FileEntryPrefix = "files/";
    public const string ToolName = "PlcMcp.Engineering.Inovance.EvidencePackage";
    public const string ToolVersion = "1";

    // Fixed so the archive layout is reproducible; 2000-01-01 stays inside the DOS date range in every time zone.
    private static readonly DateTimeOffset FixedEntryTimestamp = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly string[] Limitations =
    [
        "nativeCompiled is always false: this package never starts an IDE, compiler, simulator or PLC.",
        "buildVerified is false: no independent build evidence verifier accepted this content.",
        "File names, extensions and archive layout are not evidence of a successful compile, conversion or download.",
        "Hashes prove byte identity of the packaged working copy only; they do not prove project validity or CPU compatibility."
    ];

    /// <summary>
    /// Packages <paramref name="sourceDirectory"/> into <paramref name="destinationArchivePath"/>.
    /// The destination must be a new <c>.zip</c> path inside the workspace and outside the source directory.
    /// </summary>
    public static async Task<ReuseEvidencePackageResult> ExportAsync(
        ReuseWorkspace workspace,
        string sourceDirectory,
        string destinationArchivePath,
        string backend,
        string operation,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (string.IsNullOrWhiteSpace(backend))
        {
            throw new ArgumentException("Backend identifier cannot be empty.", nameof(backend));
        }

        if (string.IsNullOrWhiteSpace(operation))
        {
            throw new ArgumentException("Operation name cannot be empty.", nameof(operation));
        }

        var sourceFullPath = workspace.ResolveReadPath(sourceDirectory);
        if (!Directory.Exists(sourceFullPath))
        {
            throw new DirectoryNotFoundException($"Source directory not found: '{sourceFullPath}'.");
        }

        var archiveFullPath = workspace.ResolveNewPath(destinationArchivePath);
        if (!archiveFullPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Destination '{archiveFullPath}' must use the .zip extension.", nameof(destinationArchivePath));
        }

        if (WorkspacePathRules.IsSameOrChild(sourceFullPath, archiveFullPath) ||
            WorkspacePathRules.IsSameOrChild(archiveFullPath, sourceFullPath))
        {
            throw new IOException($"Destination '{archiveFullPath}' overlaps source '{sourceFullPath}'; the evidence archive must be written outside the packaged directory.");
        }

        var sourceSnapshot = await workspace.CaptureDirectoryAsync(sourceFullPath, cancellationToken).ConfigureAwait(false);

        var sourceRelativePath = WorkspacePathRules.ToPosixRelative(Path.GetRelativePath(workspace.Root, sourceFullPath));
        var manifestDocument = new ReuseEvidenceManifestDocument(
            SchemaVersion: SchemaVersion,
            Backend: backend,
            Operation: operation,
            SourceRelativePath: sourceRelativePath,
            DirectorySha256: sourceSnapshot.Sha256,
            FileCount: sourceSnapshot.Files.Count,
            TotalBytes: sourceSnapshot.Files.Sum(static file => file.Length),
            NativeCompiled: false,
            BuildVerified: false,
            VerificationStatus: "unverified",
            Limitations: Limitations,
            Files: sourceSnapshot.Files);

        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifestDocument, JsonOptions);
        var manifestSha256 = WorkspaceDigest.Sha256Hex(manifestBytes);

        var metadataDocument = new ReuseEvidenceMetadataDocument(
            SchemaVersion: SchemaVersion,
            PackageId: Guid.NewGuid().ToString("N"),
            GeneratedAtUtc: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Backend: backend,
            Operation: operation,
            SourceRelativePath: sourceRelativePath,
            ManifestEntry: ManifestEntryName,
            ManifestSha256: manifestSha256,
            FileEntryPrefix: FileEntryPrefix,
            FileCount: sourceSnapshot.Files.Count,
            TotalBytes: manifestDocument.TotalBytes,
            MaxFiles: workspace.MaxFiles,
            MaxTotalBytes: workspace.MaxTotalBytes,
            NativeCompiled: false,
            BuildVerified: false,
            VerificationStatus: "unverified",
            Tool: ToolName,
            ToolVersion: ToolVersion,
            CallerMetadata: metadata);

        var metadataBytes = JsonSerializer.SerializeToUtf8Bytes(metadataDocument, JsonOptions);
        var metadataSha256 = WorkspaceDigest.Sha256Hex(metadataBytes);

        var parentDirectory = Path.GetDirectoryName(archiveFullPath);
        if (string.IsNullOrEmpty(parentDirectory))
        {
            throw new IOException($"Destination '{archiveFullPath}' has no parent directory.");
        }

        Directory.CreateDirectory(parentDirectory);
        var temporaryPath = Path.Combine(
            parentDirectory,
            "." + Path.GetFileName(archiveFullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");

        try
        {
            await WriteArchiveAsync(
                temporaryPath,
                sourceFullPath,
                sourceSnapshot,
                manifestBytes,
                metadataBytes,
                cancellationToken).ConfigureAwait(false);

            var entries = await VerifyArchiveAsync(
                temporaryPath,
                sourceSnapshot,
                manifestBytes,
                manifestSha256,
                metadataBytes,
                metadataSha256,
                cancellationToken).ConfigureAwait(false);

            // The packaged copy must still be the copy that was captured.
            await workspace.VerifyAsync(sourceSnapshot, cancellationToken).ConfigureAwait(false);

            File.Move(temporaryPath, archiveFullPath, overwrite: false);

            var (archiveSha256, archiveLength) = await WorkspaceDigest.HashFileAsync(archiveFullPath, cancellationToken).ConfigureAwait(false);

            return new ReuseEvidencePackageResult(
                ArchivePath: archiveFullPath,
                ArchiveLength: archiveLength,
                ArchiveSha256: archiveSha256,
                SourcePath: sourceFullPath,
                Source: sourceSnapshot,
                ManifestJson: System.Text.Encoding.UTF8.GetString(manifestBytes),
                MetadataJson: System.Text.Encoding.UTF8.GetString(metadataBytes),
                Entries: entries,
                ArchiveVerified: true,
                NativeCompiled: false,
                BuildVerified: false);
        }
        catch
        {
            WorkspacePathRules.TryDeleteFile(temporaryPath);
            throw;
        }
    }

    private static async Task WriteArchiveAsync(
        string temporaryPath,
        string sourceFullPath,
        ReuseDirectorySnapshot sourceSnapshot,
        byte[] manifestBytes,
        byte[] metadataBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            temporaryPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            ReuseWorkspace.IoBufferSize,
            FileOptions.Asynchronous);

        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false);

        await WriteBytesEntryAsync(archive, ManifestEntryName, manifestBytes, cancellationToken).ConfigureAwait(false);
        await WriteBytesEntryAsync(archive, MetadataEntryName, metadataBytes, cancellationToken).ConfigureAwait(false);

        foreach (var file in sourceSnapshot.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var entry = archive.CreateEntry(FileEntryPrefix + file.RelativePath, CompressionLevel.Optimal);
            entry.LastWriteTime = FixedEntryTimestamp;

            var sourceFile = Path.Combine(sourceFullPath, WorkspacePathRules.ToPlatformRelative(file.RelativePath));
            await using var entryStream = entry.Open();
            var (sha256, length) = await CopyAndHashAsync(sourceFile, entryStream, cancellationToken).ConfigureAwait(false);

            if (length != file.Length || !string.Equals(sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Source file '{sourceFile}' changed during export; the evidence archive was not produced.");
            }
        }
    }

    private static async Task WriteBytesEntryAsync(ZipArchive archive, string entryName, byte[] content, CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        entry.LastWriteTime = FixedEntryTimestamp;

        await using var stream = entry.Open();
        await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ReuseArtifact>> VerifyArchiveAsync(
        string archivePath,
        ReuseDirectorySnapshot sourceSnapshot,
        byte[] manifestBytes,
        string manifestSha256,
        byte[] metadataBytes,
        string metadataSha256,
        CancellationToken cancellationToken)
    {
        var artifacts = new List<ReuseArtifact>();
        using var archive = ZipFile.OpenRead(archivePath);

        var expected = new HashSet<string>(StringComparer.Ordinal) { ManifestEntryName, MetadataEntryName };
        foreach (var file in sourceSnapshot.Files)
        {
            expected.Add(FileEntryPrefix + file.RelativePath);
        }

        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            if (!WorkspacePathRules.IsSafeArchiveEntryName(entry.FullName))
            {
                throw new InvalidOperationException($"Archive entry '{entry.FullName}' is not a safe relative path.");
            }

            if (!expected.Contains(entry.FullName))
            {
                throw new InvalidOperationException($"Archive contains unexpected entry '{entry.FullName}'.");
            }

            if (!entries.TryAdd(entry.FullName, entry))
            {
                throw new InvalidOperationException($"Archive contains duplicate entry '{entry.FullName}'.");
            }
        }

        if (entries.Count != expected.Count)
        {
            throw new InvalidOperationException("Archive is missing expected entries.");
        }

        var (manifestContent, manifestLength, manifestEntrySha256) = await ReadEntryBytesAsync(entries[ManifestEntryName], cancellationToken).ConfigureAwait(false);
        if (manifestLength != manifestBytes.Length ||
            !string.Equals(manifestEntrySha256, manifestSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Archive manifest entry does not match the manifest that was written.");
        }

        artifacts.Add(new ReuseArtifact(ManifestEntryName, manifestLength, manifestEntrySha256));

        var (metadataContent, metadataLength, metadataEntrySha256) = await ReadEntryBytesAsync(entries[MetadataEntryName], cancellationToken).ConfigureAwait(false);
        if (metadataLength != metadataBytes.Length ||
            !string.Equals(metadataEntrySha256, metadataSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Archive metadata entry does not match the metadata that was written.");
        }

        artifacts.Add(new ReuseArtifact(MetadataEntryName, metadataLength, metadataEntrySha256));

        var metadataRoot = ParseJsonObject(metadataContent, MetadataEntryName);
        var boundManifestHash = ReadRequiredString(metadataRoot, "manifestSha256", MetadataEntryName);
        if (!string.Equals(boundManifestHash, manifestSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Archive metadata does not bind the packaged manifest hash.");
        }

        if (ReadRequiredBoolean(metadataRoot, "nativeCompiled", MetadataEntryName) ||
            ReadRequiredBoolean(metadataRoot, "buildVerified", MetadataEntryName))
        {
            throw new InvalidOperationException("Archive metadata claims a compiled or verified build; this exporter never makes that claim.");
        }

        var manifestRoot = ParseJsonObject(manifestContent, ManifestEntryName);
        if (ReadRequiredBoolean(manifestRoot, "nativeCompiled", ManifestEntryName) ||
            ReadRequiredBoolean(manifestRoot, "buildVerified", ManifestEntryName))
        {
            throw new InvalidOperationException("Archive manifest claims a compiled or verified build; this exporter never makes that claim.");
        }

        var declaredFileCount = ReadRequiredInt32(manifestRoot, "fileCount", ManifestEntryName);
        if (declaredFileCount != sourceSnapshot.Files.Count)
        {
            throw new InvalidOperationException("Archive manifest file count does not match the captured snapshot.");
        }

        var declaredDirectoryHash = ReadRequiredString(manifestRoot, "directorySha256", ManifestEntryName);

        var verifiedFiles = new List<ReuseFileEntry>(sourceSnapshot.Files.Count);
        foreach (var expectedFile in sourceSnapshot.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var entry = entries[FileEntryPrefix + expectedFile.RelativePath];
            var (length, sha256) = await HashEntryAsync(entry, cancellationToken).ConfigureAwait(false);
            if (length != expectedFile.Length ||
                !string.Equals(sha256, expectedFile.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Archive entry '{entry.FullName}' does not match the captured snapshot.");
            }

            verifiedFiles.Add(new ReuseFileEntry(expectedFile.RelativePath, length, sha256));
            artifacts.Add(new ReuseArtifact(entry.FullName, length, sha256));
        }

        var recomputedDirectoryHash = WorkspaceDigest.ComputeDirectoryHash(verifiedFiles);
        if (!string.Equals(recomputedDirectoryHash, declaredDirectoryHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Directory hash recomputed from the archive does not match the packaged manifest.");
        }

        if (!string.Equals(recomputedDirectoryHash, sourceSnapshot.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Directory hash recomputed from the archive does not match the captured snapshot.");
        }

        return artifacts;
    }

    private static JsonElement ParseJsonObject(byte[] content, string entryName)
    {
        try
        {
            using var document = JsonDocument.Parse(content.AsMemory());
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException($"Archive entry '{entryName}' is not a JSON object.");
            }

            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Archive entry '{entryName}' is not valid JSON.", ex);
        }
    }

    private static string ReadRequiredString(JsonElement root, string propertyName, string entryName)
    {
        if (!root.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException($"Archive entry '{entryName}' is missing the '{propertyName}' string property.");
        }

        return property.GetString() ?? throw new InvalidOperationException($"Archive entry '{entryName}' has an empty '{propertyName}' property.");
    }

    private static bool ReadRequiredBoolean(JsonElement root, string propertyName, string entryName)
    {
        if (!root.TryGetProperty(propertyName, out var property) ||
            property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new InvalidOperationException($"Archive entry '{entryName}' is missing the '{propertyName}' boolean property.");
        }

        return property.GetBoolean();
    }

    private static int ReadRequiredInt32(JsonElement root, string propertyName, string entryName)
    {
        if (!root.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.Number ||
            !property.TryGetInt32(out var value))
        {
            throw new InvalidOperationException($"Archive entry '{entryName}' is missing the '{propertyName}' integer property.");
        }

        return value;
    }

    private static async Task<(string Sha256, long Length)> CopyAndHashAsync(string sourceFile, Stream destination, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(ReuseWorkspace.IoBufferSize);
        long total = 0;
        try
        {
            await using var input = new FileStream(
                sourceFile,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                ReuseWorkspace.IoBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            while (true)
            {
                var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                hash.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                total += read;
            }
        }
        catch (FileNotFoundException)
        {
            throw new IOException($"Source file '{sourceFile}' disappeared during export.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (WorkspaceDigest.ToHex(hash.GetHashAndReset()), total);
    }

    private static async Task<(long Length, string Sha256)> HashEntryAsync(ZipArchiveEntry entry, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(ReuseWorkspace.IoBufferSize);
        long total = 0;
        try
        {
            await using var stream = entry.Open();
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                hash.AppendData(buffer, 0, read);
                total += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (total, WorkspaceDigest.ToHex(hash.GetHashAndReset()));
    }

    private static async Task<(byte[] Content, long Length, string Sha256)> ReadEntryBytesAsync(ZipArchiveEntry entry, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var content = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(ReuseWorkspace.IoBufferSize);
        long total = 0;
        try
        {
            await using var stream = entry.Open();
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                hash.AppendData(buffer, 0, read);
                content.Write(buffer, 0, read);
                total += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (content.ToArray(), total, WorkspaceDigest.ToHex(hash.GetHashAndReset()));
    }
}
