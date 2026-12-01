using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PlcMcp.Engineering.Inovance;

/// <summary>
/// Deterministic hashing helpers for reuse working copies. The directory hash covers the ordered
/// (relativePath, length, sha256) tuples only, so it is stable across machines and capture order and
/// deliberately says nothing about whether the project content is valid, compiled or downloadable.
/// </summary>
internal static class WorkspaceDigest
{
    internal static string ToHex(ReadOnlySpan<byte> hash) => Convert.ToHexString(hash).ToLowerInvariant();

    internal static string Sha256Hex(ReadOnlySpan<byte> data) => ToHex(SHA256.HashData(data));

    /// <summary>Streams the file through SHA-256 and returns the digest plus the byte count actually read.</summary>
    internal static async Task<(string Sha256, long Length)> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(ReuseWorkspace.IoBufferSize);
        long total = 0;
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                ReuseWorkspace.IoBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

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

        return (ToHex(hash.GetHashAndReset()), total);
    }

    /// <summary>
    /// Deterministic directory digest. Entries are sorted ordinally by relative path and serialized as
    /// <c>path \0 length \0 sha256 \n</c>; lengths use the invariant culture.
    /// </summary>
    internal static string ComputeDirectoryHash(IReadOnlyList<ReuseFileEntry> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        var builder = new StringBuilder();
        foreach (var file in files)
        {
            builder
                .Append(file.RelativePath)
                .Append('\0')
                .Append(file.Length.ToString(CultureInfo.InvariantCulture))
                .Append('\0')
                .Append(file.Sha256)
                .Append('\n');
        }

        return Sha256Hex(Encoding.UTF8.GetBytes(builder.ToString()));
    }
}
