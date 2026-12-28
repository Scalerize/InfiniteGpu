using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial record PipelineBundle
{
    public IReadOnlyDictionary<string, byte[]>? CheckpointHeaders()
    {
        Dictionary<string, byte[]>? result = null;
        foreach (var file in Files)
        {
            if (file.CheckpointHeader == null) continue;
            (result ??= new(StringComparer.Ordinal)).Add(file.Remote, file.CheckpointHeader);
        }
        return result;
    }
}

/// <summary>Compact cache of header bytes. A replay is bound to the exact origin, revision, path and file extent.
/// Even with a valid digest the same bounded parser validates every offset, type and length.</summary>
internal static class CheckpointHeaders
{
    private const int HashBytes = SHA256.HashSizeInBytes;
    internal const int Budget = ClusterProtocol.ControlBytes / 4;

    internal static int Remaining(IReadOnlyDictionary<string, byte[]>? headers, ICollection<string> files)
    {
        if (headers == null) return Budget;
        int remaining = Budget;
        foreach (var (name, value) in headers)
        {
            if (value is not { Length: > HashBytes } || value.Length > remaining || !files.Contains(name))
                throw TensorSource.Invalid();
            remaining -= value.Length;
        }
        return remaining;
    }

    internal static byte[]? Seal(MemoryStream tape, Uri address, PipelineFile file, int remaining)
    {
        if (tape.Length + HashBytes > remaining) return null;
        var packed = new byte[HashBytes + (int)tape.Length];
        tape.GetBuffer().AsSpan(0, (int)tape.Length).CopyTo(packed.AsSpan(HashBytes));
        Digest(address, file, packed.AsSpan(HashBytes)).CopyTo(packed, 0);
        return packed;
    }

    internal static Stream? Open(Uri address, PipelineFile file, int limit)
    {
        if (file.CheckpointHeader is not { } packed) return null;
        if (packed.Length is <= HashBytes or > Budget ||
            !CryptographicOperations.FixedTimeEquals(packed.AsSpan(0, HashBytes),
                Digest(address, file, packed.AsSpan(HashBytes)))) throw TensorSource.Invalid();
        var input = new MemoryStream(packed, HashBytes, packed.Length - HashBytes, writable: false);
        return new BufferedStream(new BrotliStream(input, CompressionMode.Decompress), Math.Min(limit, 16 << 10));
    }

    private static byte[] Digest(Uri address, PipelineFile file, ReadOnlySpan<byte> content)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        string source = FormattableString.Invariant($"{address.AbsoluteUri}\0{file.Bytes}\0{file.Digest}\0");
        hash.AppendData(Encoding.UTF8.GetBytes(source));
        hash.AppendData(content);
        return hash.GetHashAndReset();
    }
}
