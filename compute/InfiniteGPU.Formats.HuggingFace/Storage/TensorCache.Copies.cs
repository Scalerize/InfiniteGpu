using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Storage;

public sealed partial class TensorCache
{
    // Hub downloads have no known digest yet. Warm and peer tensors can share
    // a digest across several names, so their physical cost is charged only once.
    private readonly record struct CacheTensor(string Name, string Key, long Bytes)
    {
        internal WeightSlice? View { get; init; }
    }

    // Null represents the ordinary full-copy path. A partial selection is built once
    // before parallel requests start, so workers never race to consume the same bytes.
    private readonly record struct TensorCopies(long Bytes, HashSet<string>? Selected)
    {
        internal bool Includes(string key) => Selected == null || Selected.Contains(key);

        internal static TensorCopies Select(StageDefinition stage, IEnumerable<CacheTensor> candidates,
            long total, long available, CancellationToken ct, bool verifiedOnly = false)
        {
            if (available >= total) return new(total, null);
            if (available <= 0) return new(0, []);

            var sizes = candidates.ToDictionary(x => x.Name, StringComparer.Ordinal);
            var shape = stage.Config.Shape;
            var values = new long[stage.Layers.Count];
            var offsets = new int[values.Length + 1];
            var tensors = new List<CacheTensor>(sizes.Count);
            var references = new Dictionary<string, int>(StringComparer.Ordinal);
            bool fromLeader = shape.Tied && (stage.Workload.ReturnToEmbedding || stage.First);
            int from = 0, first = 0, end = 0;
            long cost = 0, value = 0, best = 0;
            // Inventory reports one contiguous range. Maximize its usable weight bytes.
            // A missing entry is already resident when selecting new copies. When trimming
            // verified weights alone it is unavailable and breaks the contiguous range.
            for (int i = 0; i < values.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                bool complete = true;
                var block = WeightLayout.ForStage(shape, new(stage.Layers.Start + i, 1) { Slice = stage.Layers.Slice }, fromLeader);
                foreach (var tensor in block)
                {
                    values[i] = checked(values[i] + tensor.StorageBytes(stage.Config.SourceWeightBytes));
                    if (!sizes.TryGetValue(tensor.Name, out var item))
                    {
                        if (verifiedOnly) complete = false;
                        continue;
                    }
                    int count = references.GetValueOrDefault(item.Key);
                    if (count == 0) cost = checked(cost + item.Bytes);
                    references[item.Key] = count + 1;
                    tensors.Add(item);
                }
                offsets[i + 1] = tensors.Count;
                value = checked(value + values[i]);
                while (from <= i && (!complete || cost > available))
                {
                    for (int j = offsets[from]; j < offsets[from + 1]; j++)
                    {
                        var item = tensors[j];
                        if (--references[item.Key] == 0) cost -= item.Bytes;
                    }
                    value -= values[from++];
                }
                if (value <= best) continue;
                (first, end, best) = (from, i + 1, value);
            }

            var selected = new HashSet<string>(StringComparer.Ordinal);
            long room = available;
            for (int i = offsets[first]; i < offsets[end]; i++) Keep(tensors[i]);
            // Fill the remainder with complete tensors in transfer order. This changes
            // neither the original HTTP ranges nor the layout of the private archive.
            foreach (var item in candidates)
            {
                if (room == 0) break;
                Keep(item);
            }
            return new(available - room, selected);

            void Keep(CacheTensor item)
            {
                if (item.Bytes <= room && selected.Add(item.Key)) room -= item.Bytes;
            }
        }
    }
}
