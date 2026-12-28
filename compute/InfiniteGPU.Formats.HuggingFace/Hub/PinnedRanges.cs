using System.IO.Compression;
using System.Net;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class HubClient
{
    private const int HeaderReaders = 4;

    private async Task<(TorchCheckpoint.Index Index, byte[]? Header)> TorchIndexAsync(
        Uri address, PipelineFile file, HubReadPolicy policy, int readers, int budget, CancellationToken ct)
    {
        if (policy.CheckpointHeaders?.TryGetValue(file.Remote, out var cached) == true)
            file = file with { CheckpointHeader = cached };
        int limit = Math.Min(policy.MaxHeaderBytes, policy.MaxMetadataBytes);
        var ranges = new PinnedRanges(this, address, file.Bytes);
        using var tape = CheckpointHeaders.Open(address, file, limit);
        using var packed = tape == null && policy.CheckpointHeaders == null && budget > 0 ? new MemoryStream() : null;
        TorchCheckpoint.Index index;
        using (var stream = packed == null ? null : new BrotliStream(packed, CompressionLevel.Fastest, true))
        {
            index = await TorchCheckpoint.DescribeAsync(file.Name, file.Bytes, limit, ReadAsync, ct,
                new(tape == null ? readers : 1, stream, packed == null ? 0 : policy.LegacyProbeBytes));
        }

        if (index.MetadataBytes > policy.MaxMetadataBytes || tape != null && tape.ReadByte() != -1)
            throw new InvalidDataException("Invalid checkpoint metadata or metadata larger than server policy.");
        var header = packed == null ? file.CheckpointHeader : CheckpointHeaders.Seal(packed, address, file, budget);
        return (index, header);

        Task ReadAsync(long offset, Memory<byte> data, CancellationToken token) =>
            tape == null ? ranges.ReadAsync(offset, data, token) : tape.ReadExactlyAsync(data, token).AsTask();
    }

    // A redirect belongs to this single pinned inspection. Never persist its signed location in
    // a descriptor. OpenAsync still checks the destination, exact Content-Range and total length.
    private sealed class PinnedRanges(HubClient hub, Uri origin, long length)
    {
        private Uri? _redirect;

        internal async Task ReadAsync(long offset, Memory<byte> data, CancellationToken ct)
        {
            var redirect = Volatile.Read(ref _redirect);
            try
            {
                await hub.ReadRangeAsync(redirect ?? origin, offset, data, length, ct, redirect == null ? Remember : null);
            }
            catch (HttpRequestException e) when (redirect != null && redirect != origin && e.StatusCode is HttpStatusCode.BadRequest
                or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound
                or HttpStatusCode.Gone or HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                // Some short-lived URLs are valid for only one range. Resume with fresh
                // redirects from the same commit, never a full-file request.
                Volatile.Write(ref _redirect, origin);
                await hub.ReadRangeAsync(origin, offset, data, length, ct);
            }
        }

        private void Remember(Uri address) => Interlocked.CompareExchange(ref _redirect, address, null);
    }
}
