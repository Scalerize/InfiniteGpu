using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;

namespace InfiniteGPU.Compute.Storage;

public static partial class AdapterArchive
{
    private sealed class ExportCursor : IDisposable
    {
        internal readonly IncrementalHash Digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        internal long Offset;
        public void Dispose() => Digest.Dispose();
    }

    /// <summary>Merge complete checkpoints into a forward-only response. On failure the caller
    /// must abort the response: a prefix may already have reached the client.</summary>
    public static async Task ExportToAsync(StageDefinition stage, IReadOnlyList<CheckpointPart> parts,
        HttpClient client, Func<string, Uri> validate, Stream destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!stage.First || !stage.Last || stage.Layers.Slice != null || !destination.CanWrite)
            throw new ArgumentException("Expected a complete adapter and writable output.");
        var target = new AdapterCheckpoint(stage);
        var copies = Plan(stage, target, parts, validate);
        // The global ordinal order (1, 10, 11, 2) can split a shard into multiple runs.
        // It preserves the relative order within each shard, so only its digest needs to survive.
        var cursors = new Dictionary<Source, ExportCursor>(ReferenceEqualityComparer.Instance);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            using var layer = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int i = 0; i < copies.Length;)
            {
                ct.ThrowIfCancellationRequested();
                int first = i;
                var source = copies[i].From;
                if (!cursors.TryGetValue(source, out var cursor))
                    cursors.Add(source, cursor = new ExportCursor());
                long offset = cursor.Offset;
                long end = offset == 0 ? source.Layout.HeaderLength : offset;
                do
                {
                    var block = copies[i++].Block;
                    if (block.Offset != end || block.Length <= 0)
                        throw new InvalidDataException("Non-contiguous adapter factors.");
                    end = checked(end + block.Length);
                } while (i < copies.Length && ReferenceEquals(copies[i].From, source));

                using var request = new HttpRequestMessage(HttpMethod.Get, source.Address);
                if (offset != 0 || end != source.Layout.Length)
                    request.Headers.Range = new RangeHeaderValue(offset, end - 1);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                CheckResponse(response, offset, end, source.Layout.Length);
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                if (offset == 0)
                {
                    await source.Layout.CheckHeaderAsync(input, buffer, ct);
                    cursor.Digest.AppendData(source.Layout.Header);
                }
                if (first == 0)
                {
                    await destination.WriteAsync(target.HeaderMemory, ct);
                    await destination.FlushAsync(ct);
                }
                for (int j = first; j < i; j++)
                    await ExportBlockAsync(copies[j], input, destination, buffer, cursor.Digest, layer, ct);
                cursor.Offset = end;
                if (end != source.Layout.Length) continue;
                cursors.Remove(source);
                cursor.Dispose();
            }
            if (cursors.Count != 0) throw new InvalidDataException("Incomplete adapter export.");
        }
        finally
        {
            foreach (var cursor in cursors.Values) cursor.Dispose();
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static void CheckResponse(HttpResponseMessage response, long start, long end, long length)
    {
        var headers = response.Content.Headers;
        bool complete = start == 0 && end == length;
        if (headers.ContentLength != end - start || (complete
            ? response.StatusCode != HttpStatusCode.OK
            : response.StatusCode != HttpStatusCode.PartialContent || headers.ContentRange is not { Unit: "bytes" } range ||
                range.From != start || range.To != end - 1 || range.Length != length))
            throw new InvalidDataException("Unexpected adapter byte range.");
    }

    private static async Task ExportBlockAsync(Copy copy, Stream input, Stream output, byte[] buffer,
        IncrementalHash all, IncrementalHash layer, CancellationToken ct)
    {
        var (source, block, _) = copy;
        var hashes = source.Part.LayerHashes;
        // Hold the final chunk until every digest ending here is verified, including old whole-file hashes.
        int tail = (int)((block.Length - 1) % buffer.Length + 1);
        await AdapterCheckpoint.TransferBlockAsync(input, output, block.Length - tail, buffer,
            hashes == null ? null : layer, all, ct);
        var final = buffer.AsMemory(0, tail);
        await input.ReadExactlyAsync(final, ct);
        all.AppendData(final.Span);
        if (hashes != null)
        {
            layer.AppendData(final.Span);
            int offset = (block.Layer - source.First) * SHA256.HashSizeInBytes;
            VerifyDigest(layer, hashes.AsSpan(offset, SHA256.HashSizeInBytes));
        }
        if (block.Offset + block.Length == source.Layout.Length)
            VerifyDigest(all, Convert.FromHexString(source.Part.Sha256));
        await output.WriteAsync(final, ct);
    }

    private static void VerifyDigest(IncrementalHash hash, ReadOnlySpan<byte> expected)
    {
        Span<byte> actual = stackalloc byte[SHA256.HashSizeInBytes];
        hash.GetHashAndReset(actual);
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
            throw new InvalidDataException("Adapter integrity check failed.");
    }
}
