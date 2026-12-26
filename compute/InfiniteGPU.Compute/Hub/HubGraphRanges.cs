using System.Buffers.Binary;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Read contiguous rows or a column band into one tightly packed stage tensor.</summary>
public readonly record struct GraphRange(string Location, long Start, long Stride, int Run, Memory<byte> Target);
public sealed record GraphAsset(long Bytes, IReadOnlyDictionary<string, WeightSlice>? Tensors);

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
            Dictionary<string, WeightSlice>? tensors = null;
            if (inspectHeaders && file.Remote.EndsWith(".safetensors", StringComparison.Ordinal))
            {
                var uri = Address(bundle, file);
                var leading = new byte[sizeof(long)];
                if (file.Bytes < 10) throw new InvalidDataException("Invalid checkpoint length.");
                await ReadRangeAsync(uri, 0, leading, file.Bytes, ct);
                long length = BinaryPrimitives.ReadInt64LittleEndian(leading);
                if (length < 2 || length > policy.MaxHeaderBytes || length > file.Bytes - 8 ||
                    (metadata += length) > policy.MaxMetadataBytes)
                    throw new InvalidDataException("External weight headers exceed the metadata budget.");
                var header = GC.AllocateUninitializedArray<byte>((int)length);
                await ReadRangeAsync(uri, 8, header, file.Bytes, ct);
                tensors = new(StringComparer.Ordinal);
                SafeTensorArchive.ParseHeader(tensors, key, header, file.Bytes);
            }
            assets.Add(key, new(file.Bytes, tensors));
        }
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
        {
            _hub = hub;
            Assets = assets;
            _files = bundle.Files.ToDictionary(f => paths[f.Remote], f => (Address(bundle, f), f), StringComparer.Ordinal);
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
                if (!_files.TryGetValue(range.Location, out var item) || range.Run <= 0 ||
                    range.Stride < range.Run || range.Start < 0 || range.Target.Length == 0 ||
                    range.Target.Length % range.Run != 0 || range.Target.Length > limit - total ||
                    range.Start > item.Source.Bytes - range.Run ||
                    range.Target.Length / range.Run - 1 > (item.Source.Bytes - range.Start - range.Run) / range.Stride)
                    throw new InvalidDataException("Invalid pinned ONNX weight range.");
                total += range.Target.Length;
                count += range.Target.Length / range.Run;
                if (count > MaxRuns) throw new InvalidDataException("Too many ONNX weight ranges for one stage.");
            }

            // Contiguous weights share one request, even when their ONNX headers
            // sit between them in the destination graph. Never span unassigned gaps.
            var parts = Parts().OrderBy(p => p.Location, StringComparer.Ordinal).ThenBy(p => p.Start).ToArray();
            await Parallel.ForEachAsync(Groups(), new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 },
                async (group, token) =>
                {
                    var first = parts[group.Start];
                    var last = parts[group.End - 1];
                    var (address, file) = _files[first.Location];
                    using var reader = new RangeReader(_hub, address, first.Start, last.Start + last.Target.Length - 1,
                        file.Bytes, token);
                    for (int i = group.Start; i < group.End; i++)
                    {
                        var target = parts[i].Target;
                        while (!target.IsEmpty)
                        {
                            int bytes = await reader.ReadAsync(target);
                            target = target[bytes..];
                        }
                    }
                });
            foreach (var range in ranges)
            {
                var file = _files[range.Location].Source;
                if (range.Start == 0 && range.Target.Length == file.Bytes && file.Digest is { } digest &&
                    !Convert.ToHexString(SHA256.HashData(range.Target.Span)).Equals(digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Corrupt ONNX weight file.");
            }
            return total;

            IEnumerable<(int Start, int End)> Groups()
            {
                int first = 0;
                for (int i = 1; i < parts.Length; i++)
                {
                    if (parts[i].Location == parts[first].Location &&
                        parts[i - 1].Start + parts[i - 1].Target.Length == parts[i].Start &&
                        parts[i].Start + parts[i].Target.Length - parts[first].Start <= RangeThreshold) continue;
                    yield return (first, i);
                    first = i;
                }
                if (first < parts.Length) yield return (first, parts.Length);
            }

            IEnumerable<GraphRange> Parts()
            {
                foreach (var range in ranges)
                    for (int offset = 0; offset < range.Target.Length; offset += range.Run)
                    {
                        long start = range.Start + offset / range.Run * range.Stride;
                        var run = range.Target.Slice(offset, range.Run);
                        while (!run.IsEmpty)
                        {
                            int take = Math.Min(run.Length, (int)RangeThreshold);
                            yield return range with { Start = start, Target = run[..take] };
                            run = run[take..];
                            start += take;
                        }
                    }
            }
        }
    }
}
