using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Read contiguous rows or a column band into one tightly packed stage tensor.</summary>
public readonly record struct GraphRange(string Location, long Start, long Stride, int Run, Memory<byte> Target);
public sealed record GraphAsset(long Bytes, IReadOnlyDictionary<string, WeightSlice>? Tensors)
{
    internal GraphStorage? Storage { get; init; }
    // Admission must cover the stored object and its dense, sliceable address space.
    public long Reservation => Math.Max(Bytes, Storage?.AddressBytes ?? 0);
}

public sealed partial class HubClient
{
    public async Task<GraphRanges> OpenGraphRangesAsync(HubGraph graph, IEnumerable<string> locations,
        long maximum, bool inspectHeaders, CancellationToken ct, HubReadPolicy? policy = null)
    {
        policy ??= new();
        var (bundle, paths) = await GraphFilesAsync(graph, locations, false, maximum, ct, policy);
        var assets = new Dictionary<string, GraphAsset>(StringComparer.Ordinal);
        long metadata = 0;
        foreach (var file in bundle.Files)
        {
            string key = paths[file.Remote];
            if (graph.Captured && !file.Remote.EndsWith(".safetensors", StringComparison.Ordinal) &&
                (inspectHeaders || IsConverted(file.Remote) || GgufWeight(file.Remote)))
            {
                var storage = await ReadCaptureStorageAsync(Address(bundle, file), file, key, policy, metadata, ct);
                metadata = checked(metadata + storage.MetadataBytes);
                assets.Add(key, storage.AsGraphAsset());
                continue;
            }
            Dictionary<string, WeightSlice>? tensors = null;
            if (inspectHeaders && file.Remote.EndsWith(".safetensors", StringComparison.Ordinal))
            {
                var uri = Address(bundle, file);
                var header = await ReadStateHeaderAsync(uri, file.Bytes, policy, metadata, ct);
                metadata += header.Length + sizeof(long);
                tensors = new(StringComparer.Ordinal);
                SafeTensorArchive.ParseHeader(tensors, key, header, file.Bytes);
            }
            assets.Add(key, new(file.Bytes, tensors));
        }
        if (assets.Values.Sum(asset => asset.Reservation) > maximum)
            throw new InvalidDataException("The uncompressed checkpoint exceeds the configured model size.");
        return new GraphRanges(this, bundle, paths, assets);
    }

    public sealed class GraphRanges
    {
        public const int MaxRuns = 65536;
        private readonly HubClient _hub;
        private readonly Dictionary<string, (Uri Address, PipelineFile Source)> _files;
        public IReadOnlyDictionary<string, GraphAsset> Assets { get; }

        internal GraphRanges(HubClient hub, PipelineBundle bundle, Dictionary<string, string> paths,
            Dictionary<string, GraphAsset> assets)
            : this(hub, bundle.Files.ToDictionary(f => paths[f.Remote], f => (Address(bundle, f), f),
                StringComparer.Ordinal), assets) { }

        internal GraphRanges(HubClient hub, Dictionary<string, (Uri Address, PipelineFile Source)> files,
            Dictionary<string, GraphAsset> assets)
        {
            _hub = hub;
            Assets = assets;
            _files = files;
        }

        public async Task<long> ReadAsync(IReadOnlyList<GraphRange> ranges, long limit, CancellationToken ct)
        {
            // Validate the entire transfer before requesting its first byte. The lower
            // layer checks exact Content-Range and resumes strictly at the unread suffix.
            long count = 0;
            long total = 0;
            foreach (var range in ranges)
            {
                ct.ThrowIfCancellationRequested();
                if (!Assets.TryGetValue(range.Location, out var asset) || range.Run <= 0 ||
                    range.Stride < range.Run || range.Start < 0 || range.Target.Length == 0 ||
                    range.Target.Length % range.Run != 0 || range.Target.Length > limit - total ||
                    range.Start > asset.Reservation - range.Run ||
                    range.Target.Length / range.Run - 1 > (asset.Reservation - range.Start - range.Run) / range.Stride)
                    throw new InvalidDataException("Invalid pinned ONNX weight range.");
                total += range.Target.Length;
                count += range.Target.Length / range.Run;
                if (count > MaxRuns) throw new InvalidDataException("Too many ONNX weight ranges for one stage.");
            }

            // Contiguous weights share one request, even when their ONNX headers
            // sit between them in the destination graph. Never span unassigned gaps.
            var parts = Parts().Take(MaxRuns + 1).OrderBy(p => p.Location, StringComparer.Ordinal)
                .ThenBy(p => p.Start).ToArray();
            if (parts.Length > MaxRuns) throw new InvalidDataException("Too many physical tensor ranges.");
            long transfer = 0;
            foreach (var piece in parts)
            {
                int bytes = piece.TransferBytes;
                if (piece.Start < 0 || bytes < 1 || bytes > limit - transfer ||
                    piece.Start > _files[piece.Location].Source.Bytes - bytes)
                    throw new InvalidDataException("The physical tensor ranges exceed the stage limit.");
                transfer += bytes;
            }
            await Parallel.ForEachAsync(Groups(), new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 },
                async (group, token) =>
                {
                    var first = parts[group.Start];
                    var last = parts[group.End - 1];
                    var (address, file) = _files[first.Location];
                    using var reader = new RangeReader(_hub, address, first.Start, last.Start + last.TransferBytes - 1,
                        file.Bytes, token);
                    Func<Memory<byte>, ValueTask> copy = ReadFullyAsync;
                    for (int i = group.Start; i < group.End; i++)
                        await parts[i].FillAsync(copy, token).ConfigureAwait(false);

                    async ValueTask ReadFullyAsync(Memory<byte> target)
                    {
                        while (!target.IsEmpty)
                        {
                            int bytes = await reader.ReadAsync(target);
                            if (bytes <= 0) throw new EndOfStreamException();
                            target = target[bytes..];
                        }
                    }
                });
            foreach (var range in ranges)
            {
                var file = _files[range.Location].Source;
                if (Assets[range.Location].Storage == null && range.Start == 0 &&
                    range.Target.Length == file.Bytes && file.Digest is { } digest &&
                    !Convert.ToHexString(SHA256.HashData(range.Target.Span)).Equals(digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Corrupt ONNX weight file.");
            }
            return transfer;

            IEnumerable<(int Start, int End)> Groups()
            {
                int first = 0;
                for (int i = 1; i < parts.Length; i++)
                {
                    if (parts[i].Location == parts[first].Location &&
                        parts[i - 1].Start + parts[i - 1].TransferBytes == parts[i].Start &&
                        parts[i].Start + parts[i].TransferBytes - parts[first].Start <= RangeThreshold) continue;
                    yield return (first, i);
                    first = i;
                }
                if (first < parts.Length) yield return (first, parts.Length);
            }

            IEnumerable<GraphPiece> Parts()
            {
                foreach (var range in ranges)
                    for (int offset = 0; offset < range.Target.Length; offset += range.Run)
                    {
                        long start = range.Start + offset / range.Run * range.Stride;
                        var run = range.Target.Slice(offset, range.Run);
                        while (!run.IsEmpty)
                        {
                            int take = Math.Min(run.Length, (int)RangeThreshold);
                            var piece = range with { Start = start, Target = run[..take] };
                            if (Assets[range.Location].Storage is { } storage)
                            {
                                foreach (var segment in storage.Split(piece)) yield return segment;
                            }
                            else yield return new(piece.Location, piece.Start, piece.Target);
                            run = run[take..];
                            start += take;
                        }
                    }
            }
        }
    }
}
