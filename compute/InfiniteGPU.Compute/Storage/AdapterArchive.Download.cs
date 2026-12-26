using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Storage;

public static partial class AdapterArchive
{
    private sealed record Source(AdapterCheckpoint Layout, CheckpointPart Part, Uri Address, int First);
    private readonly record struct Copy(Source From, AdapterCheckpoint.Block Block, long Target);

    public static async Task<byte[]> DownloadAsync(StageDefinition stage, IReadOnlyList<CheckpointPart> parts,
        HttpClient client, Func<string, Uri> validate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var target = new AdapterCheckpoint(stage);
        var result = target.Allocate(out _);
        using var buffer = new MemoryStream(result);
        await TransferAsync(stage, target, parts, client, validate, buffer, ct);
        return result;
    }

    /// <summary>Transfer authenticated factors directly to a stage in canonical file order.
    /// A legacy file has only a whole-file digest. Its selected data can arrive out of order
    /// and must be verified before sending any of it to a non-seekable destination.</summary>
    public static Task DownloadToAsync(StageDefinition stage, IReadOnlyList<CheckpointPart> parts,
        HttpClient client, Func<string, Uri> validate, Stream destination, CancellationToken ct) =>
        DownloadToAsync(stage, parts, client, validate, destination, null, ct);

    public static async Task DownloadToAsync(StageDefinition stage, IReadOnlyList<CheckpointPart> parts,
        HttpClient client, Func<string, Uri> validate, Stream destination, string? spoolDirectory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var target = new AdapterCheckpoint(stage);
        if (destination.CanSeek || parts.All(p => p.LayerHashes != null))
        {
            await TransferAsync(stage, target, parts, client, validate, destination, ct);
            return;
        }
        // The provider reserves scratch on the private archive volume, which may differ from TEMP.
        if (spoolDirectory != null && (File.GetAttributes(spoolDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Unexpected adapter storage redirection.");
        await using var spool = new FileStream(Path.Combine(spoolDirectory ?? Path.GetTempPath(), Path.GetRandomFileName()),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        await TransferAsync(stage, target, parts, client, validate, spool, ct);
        spool.Position = 0;
        await spool.CopyToAsync(destination, ct);
    }

    private static async Task TransferAsync(StageDefinition stage, AdapterCheckpoint target,
        IReadOnlyList<CheckpointPart> parts, HttpClient client, Func<string, Uri> validate, Stream destination,
        CancellationToken ct)
    {
        var copies = Plan(stage, target, parts, validate);
        var selection = AdapterSelection.For(stage, target);
        if (destination.CanSeek) destination.Position = 0;
        await destination.WriteAsync(target.HeaderMemory, ct);
        if (copies.Length == 0)
        {
            if (destination.CanSeek) destination.SetLength(target.Length);
            return;
        }
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            // Old sources must be read exactly once, in source order. The overlapping
            // layers belong to disjoint intervals of the destination.
            foreach (var legacy in copies.Where(c => c.From.Part.LayerHashes == null).GroupBy(c => c.From))
                await ReadLegacyAsync(client, legacy.Key, legacy.OrderBy(c => c.Block.Offset), destination, buffer, selection, ct);

            for (int i = 0; i < copies.Length;)
            {
                var item = copies[i++];
                var source = item.From;
                if (source.Part.LayerHashes is not { } hashes) continue;
                long start = item.Block.Offset, end = checked(start + item.Block.Length);
                int first = i - 1;
                while (i < copies.Length && ReferenceEquals(copies[i].From, source) && copies[i].Block.Offset == end)
                    end = checked(end + copies[i++].Block.Length);

                using var request = new HttpRequestMessage(HttpMethod.Get, source.Address);
                request.Headers.Range = new RangeHeaderValue(start, end - 1);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                var headers = response.Content.Headers;
                if (response.StatusCode != HttpStatusCode.PartialContent || headers.ContentRange is not { Unit: "bytes" } range ||
                    range.From != start || range.To != end - 1 || range.Length != source.Layout.Length ||
                    headers.ContentLength != end - start)
                    throw new InvalidDataException("Unexpected adapter byte range.");
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                if (destination.CanSeek) destination.Position = item.Target;
                for (int j = first; j < i; j++)
                {
                    var block = copies[j].Block;
                    int offset = (block.Layer - source.First) * SHA256.HashSizeInBytes;
                    if (selection != null)
                    {
                        await TransferSelectionAsync(stream, destination, block, selection, buffer, hash,
                            hashes.AsMemory(offset, SHA256.HashSizeInBytes), ct);
                        continue;
                    }
                    await AdapterCheckpoint.TransferBlockAsync(stream, destination, block.Length, buffer, hash, null, ct);
                    if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),
                        hashes.AsSpan(offset, SHA256.HashSizeInBytes)))
                        throw new InvalidDataException("Adapter layer integrity check failed.");
                }
            }
            if (destination.CanSeek)
            {
                destination.SetLength(target.Length);
                destination.Position = target.Length;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static Copy[] Plan(StageDefinition stage, AdapterCheckpoint target,
        IReadOnlyList<CheckpointPart> parts, Func<string, Uri> validate)
    {
        if (target.Matrices.IsEmpty)
        {
            if (parts.Count != 0) throw new InvalidDataException("This worker needs no adapter files.");
            return [];
        }
        var blocks = new Copy[stage.Layers.Count];
        int next = stage.Layers.Start;
        foreach (var part in parts)
        {
            var layers = new LayerRange(part.Start, part.Count);
            layers.Validate(stage.Config.NumHiddenLayers);
            int first = Math.Max(layers.Start, stage.Layers.Start), end = Math.Min(layers.End, stage.Layers.End);
            if (first != next || end <= first || part.Sha256 is not { Length: 64 } ||
                !part.Sha256.All(char.IsAsciiHexDigit) ||
                part.LayerHashes != null && part.LayerHashes.Length != (long)(end - first) * SHA256.HashSizeInBytes)
                throw new InvalidDataException("Missing, overlapping or invalid adapter ranges.");
            next = end;
            var layout = layers == stage.Layers ? target : new AdapterCheckpoint(stage with { Layers = layers });
            var source = new Source(layout, part, validate(part.Url), first);
            for (int layer = first; layer < end; layer++)
            {
                var block = layout.GetBlock(layer);
                var dest = target.GetBlock(layer);
                if (stage.Layers.Slice == null && block.Length != dest.Length)
                    throw new InvalidDataException("Adapter layer sizes disagree.");
                blocks[layer - stage.Layers.Start] = new(source, block, dest.Offset);
            }
        }
        if (next != stage.Layers.End) throw new InvalidDataException("Incomplete adapter.");
        Array.Sort(blocks, static (a, b) => a.Target.CompareTo(b.Target));
        return blocks;
    }

    private static async Task ReadLegacyAsync(HttpClient client, Source source, IEnumerable<Copy> copies,
        Stream output, byte[] buffer, AdapterSelection? selection, CancellationToken ct)
    {
        using var response = await client.GetAsync(source.Address, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength != source.Layout.Length)
            throw new InvalidDataException("Unexpected checkpoint size.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await source.Layout.CheckHeaderAsync(input, buffer, ct);
        all.AppendData(source.Layout.Header);
        long cursor = source.Layout.HeaderLength;
        foreach (var copy in copies)
        {
            long length = copy.Block.Length;
            await AdapterCheckpoint.TransferBlockAsync(input, Stream.Null, copy.Block.Offset - cursor, buffer, null, all, ct);
            output.Position = copy.Target;
            if (selection == null)
                await AdapterCheckpoint.TransferBlockAsync(input, output, length, buffer, null, all, ct);
            else
                await TransferSelectionAsync(input, output, copy.Block, selection, buffer, all, default, ct);
            cursor = copy.Block.Offset + length;
        }
        await AdapterCheckpoint.TransferBlockAsync(input, Stream.Null, source.Layout.Length - cursor, buffer, null, all, ct);
        if (!CryptographicOperations.FixedTimeEquals(all.GetHashAndReset(), Convert.FromHexString(source.Part.Sha256)))
            throw new InvalidDataException("Checkpoint integrity check failed.");
    }

    // Hash the unmodified source bytes before compacting each read in place.
    // Only the assigned factors reach the destination or the legacy spool.
    private static async Task TransferSelectionAsync(Stream input, Stream output, AdapterCheckpoint.Block block,
        AdapterSelection selection, byte[] buffer, IncrementalHash hash, ReadOnlyMemory<byte> expected, CancellationToken ct)
    {
        using var ranges = selection.Parts(block).GetEnumerator();
        bool more = ranges.MoveNext();
        int tail = -1;
        long offset = 0;
        while (offset < block.Length)
        {
            int count = (int)Math.Min(block.Length - offset, buffer.Length);
            await input.ReadExactlyAsync(buffer.AsMemory(0, count), ct);
            hash.AppendData(buffer, 0, count);
            int kept = 0;
            while (more && ranges.Current.Start < offset + count)
            {
                var part = ranges.Current;
                long first = Math.Max(offset, part.Start);
                long end = Math.Min(offset + count, part.Start + part.Length);
                int size = checked((int)(end - first));
                buffer.AsSpan((int)(first - offset), size).CopyTo(buffer.AsSpan(kept));
                kept += size;
                if (end < part.Start + part.Length) break;
                more = ranges.MoveNext();
            }
            offset += count;
            if (offset == block.Length && more) throw new InvalidDataException("Truncated adapter factor.");
            // A trailing discarded row can invalidate this layer. Do not let a
            // pipe reader finish importing it before authentication succeeds.
            if (offset == block.Length && !expected.IsEmpty)
            {
                VerifyDigest(hash, expected.Span);
                if (tail >= 0) buffer[kept++] = (byte)tail;
                if (kept == 0) throw new InvalidDataException("Missing adapter factor.");
            }
            else if (kept > 0 && !more && !expected.IsEmpty) tail = buffer[--kept];
            if (kept > 0) await output.WriteAsync(buffer.AsMemory(0, kept), ct);
        }
    }
}
