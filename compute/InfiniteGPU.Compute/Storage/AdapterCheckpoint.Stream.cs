using System.Buffers;
using System.Security.Cryptography;

namespace InfiniteGPU.Compute.Storage;

public sealed record AdapterDigests(string Sha256, byte[] LayerHashes);

public sealed partial class AdapterCheckpoint
{
    internal ReadOnlyMemory<byte> HeaderMemory => _header;
    internal IEnumerable<Block> FileBlocks => _blocks.OrderBy(b => b.Offset);

    /// <summary>Verify the descriptor before importing any parameter. The header length follows
    /// from the accepted model and rank and is never read as an allocation size from the stream.</summary>
    public void ReadHeader(Stream input)
    {
        Span<byte> scratch = stackalloc byte[1024];
        int offset = 0;
        while (offset < _header.Length)
        {
            var bytes = scratch[..Math.Min(scratch.Length, _header.Length - offset)];
            input.ReadExactly(bytes);
            if (!bytes.SequenceEqual(_header.AsSpan(offset, bytes.Length)))
                throw new InvalidDataException("Incompatible checkpoint metadata.");
            offset += bytes.Length;
        }
    }

    public void WriteHeader(Stream output) => output.Write(_header);

    /// <summary>Transfer one complete checkpoint from a bounded file or private pipe.
    /// Leave any subsequent pipe message untouched.</summary>
    public async Task<AdapterDigests> TransferAsync(Stream input, Stream output, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var hashes = new byte[checked(_blocks.Length * SHA256.HashSizeInBytes)];
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            await CheckHeaderAsync(input, buffer, ct);
            all.AppendData(_header);
            await output.WriteAsync(_header, ct);
            foreach (var block in FileBlocks)
            {
                await TransferBlockAsync(input, output, block.Length, buffer, digest, all, ct);
                digest.GetHashAndReset(hashes.AsSpan((block.Layer - Layers.Start) * SHA256.HashSizeInBytes,
                    SHA256.HashSizeInBytes));
            }
            return new(Convert.ToHexString(all.GetHashAndReset()), hashes);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal async Task CheckHeaderAsync(Stream input, byte[] buffer, CancellationToken ct)
    {
        for (int i = 0; i < _header.Length;)
        {
            int count = Math.Min(buffer.Length, _header.Length - i);
            await input.ReadExactlyAsync(buffer.AsMemory(0, count), ct);
            if (!buffer.AsSpan(0, count).SequenceEqual(_header.AsSpan(i, count)))
                throw new InvalidDataException("Incompatible checkpoint metadata.");
            i += count;
        }
    }

    internal static async Task TransferBlockAsync(Stream input, Stream output, long length, byte[] buffer,
        IncrementalHash? digest, IncrementalHash? all, CancellationToken ct)
    {
        while (length > 0)
        {
            int count = (int)Math.Min(length, buffer.Length);
            var bytes = buffer.AsMemory(0, count);
            await input.ReadExactlyAsync(bytes, ct);
            digest?.AppendData(bytes.Span);
            all?.AppendData(bytes.Span);
            await output.WriteAsync(bytes, ct);
            length -= count;
        }
    }
}
