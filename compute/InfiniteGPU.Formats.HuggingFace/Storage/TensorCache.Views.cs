using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Storage;

public sealed partial class TensorCache
{
    // The full index belongs to the same pinned revision. Its digests must
    // never be installed as the identities of smaller tensors. Stream the
    // selected bytes straight to the uncommitted private archive instead.
    private async Task RestoreWholeAsync(StageDefinition stage, List<HubWeight> pending, Dictionary<string, string> whole,
        StageArchive archive, int connections, HubProgress progress, CancellationToken ct)
    {
        var targets = pending.Where(w => whole.ContainsKey(w.Slice.Name))
            .ToDictionary(w => w.Slice.Name, w => w.Slice, StringComparer.Ordinal);
        if (targets.Count == 0) return;
        var model = stage.Config.Shape;
        var restored = await RestoreAsync(Views(), archive, connections, ct, progress);
        pending.RemoveAll(w => whole.TryGetValue(w.Slice.Name, out var key) && restored.Contains(key));

        IEnumerable<CacheTensor> Views()
        {
            foreach (var shape in WeightLayout.RemoteStage(model, stage.Layers, stage.Workload.ReturnToEmbedding))
            {
                ct.ThrowIfCancellationRequested();
                if (!targets.TryGetValue(shape.Name, out var item)) continue;
                var source = item with
                {
                    Offset = 0, PreviousPayloadEnd = -1, SourceLayout = null, Dimensions = shape.Dimensions,
                    Length = TensorSource.ByteLength(item.DType, shape.Dimensions)
                };
                var view = WeightLayout.Assigned(model, stage.Layers.Slice!, source);
                if (view.Length != item.Length || TensorSource.End(view) > source.Length) throw TensorSource.Invalid();
                yield return new(shape.Name, whole[shape.Name], source.Length) { View = view };
            }
        }
    }

    private static async Task<bool> RestoreViewsAsync(IGrouping<string, CacheTensor> group, StageArchive archive,
        FileInfo source, CancellationToken ct)
    {
        // Aliases of the same view use one pass over the source and fan out to
        // disjoint offsets. A corrupt unused byte invalidates the source too.
        foreach (var aliases in group.GroupBy(t => (t.View!.Offset, t.View.Length, t.View.SourceLayout)))
        {
            var offsets = aliases.Select(t => archive.Offset(t.Name)).ToArray();
            var digest = await CopyWithHashAsync(source.FullName, archive.Stream, ct, source.Length, offsets,
                aliases.First().View);
            if (Convert.ToHexString(digest) != group.Key) return false;
        }
        return true;
    }

    // The input has already been hashed. Compact each chunk in place to keep
    // local IO sequential even for millions of narrow output columns.
    private static int Compact(WeightSlice view, Span<byte> data, long position)
    {
        int kept = 0;
        if (view.SourceLayout is { Split: true, Parts: { } parts })
        {
            foreach (var part in parts) kept = Keep(data, position, kept, part.Start, part.Length);
        }
        else if (view.SourceLayout is { Stride: > 0 } rows)
        {
            long width = view.Length / rows.StrideRows;
            long row = Math.Max(0, (position - view.Offset) / rows.Stride);
            for (; row < rows.StrideRows; ++row)
            {
                long first = checked(view.Offset + row * rows.Stride);
                if (first >= position + data.Length) break;
                kept = Keep(data, position, kept, first, width);
            }
        }
        else kept = Keep(data, position, 0, view.Offset, view.Length);
        return kept;

        static int Keep(Span<byte> data, long position, int kept, long start, long length)
        {
            long first = Math.Max(position, start), last = Math.Min(position + data.Length, checked(start + length));
            if (first >= last) return kept;
            int count = (int)(last - first);
            data.Slice((int)(first - position), count).CopyTo(data[kept..]);
            return kept + count;
        }
    }
}
