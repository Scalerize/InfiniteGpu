using System.Buffers;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Compute.Storage;

public sealed record TransferReport(long AssignedBytes, long TransferredBytes, int Tensors, int Missing)
{
    public long ReusedBytes => AssignedBytes - TransferredBytes;
}

public static class StageTransfer
{
    public static async Task<TransferReport> SendAsync(IMessageChannel peer, WeightManifest manifest, WeightCatalog archive,
        int frameLimit, int chunkSize, CancellationToken ct)
    {
        await peer.SendJsonAsync(MessageKind.Assignment, manifest, ct);
        var missing = (await peer.ReceiveAsync(frameLimit, ct)).Read<string[]>(MessageKind.Missing);
        var authorized = manifest.Weights.Select(x => x.Sha256).ToHashSet(StringComparer.Ordinal);
        if (missing.Any(k => !authorized.Remove(k)))
            throw new InvalidDataException("Peer requested duplicate or unassigned weights.");
        long total = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            foreach (var digest in missing)
            {
                var slice = archive.Resolve(digest);
                await using var source = new FileStream(slice.File, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                source.Position = slice.Offset;
                long left = slice.Length;
                while (left > 0)
                {
                    var block = buffer.AsMemory(0, (int)Math.Min(chunkSize, left));
                    await source.ReadExactlyAsync(block, ct);
                    await peer.SendAsync(MessageKind.Block, block, ct);
                    left -= block.Length;
                    total += block.Length;
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        return new(manifest.DistinctBytes, total, manifest.Weights.Length, missing.Length);
    }

    public static async Task<WeightManifest> ReceiveAsync(IMessageChannel peer, TensorCache cache, long memoryLimit,
        int frameLimit, int chunkSize, CancellationToken ct)
    {
        var manifest = (await peer.ReceiveAsync(frameLimit, ct)).Read<WeightManifest>(MessageKind.Assignment);
        var pending = await cache.PrepareAsync(manifest, memoryLimit, ct);
        await peer.SendJsonAsync(MessageKind.Missing, pending.Select(x => x.Sha256).ToArray(), ct);
        foreach (var descriptor in pending)
            await cache.StoreAsync(descriptor, ReadChunk, ct);
        return manifest;

        async ValueTask<byte[]> ReadChunk(int remaining, CancellationToken token)
        {
            var block = await peer.ReceiveAsync(Math.Min(chunkSize, remaining), token);
            block.Ensure(MessageKind.Block);
            return block.Body;
        }
    }
}
