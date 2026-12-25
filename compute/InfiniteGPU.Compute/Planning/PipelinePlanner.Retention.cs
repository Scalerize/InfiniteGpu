namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    // Do this once, after the cohort, layer cuts, context and KV layout are fixed.
    // The local cache on disk already owns these exact tensors. No extra shard
    // is fetched, and no resident stage loses memory to another worker.
    private static PlacementAttempt RetainProjections(TransformerShape model, PlacementAttempt attempt,
        IReadOnlyList<WorkerOffer> offers, PlacementOptions options)
    {
        var job = attempt.Workload;
        if (attempt.Placement is not { } placement || !job.StreamWeights || job.Training ||
            !ProjectionRetention.Supports(model)) return attempt;
        long visits = options.Frames(job, model);
        long headVisits = (long)job.Frames * options.InferenceSequences;
        if (visits <= 1) return attempt;

        long remaining = options.SharedMemoryBytes == 0 ? long.MaxValue :
            options.SharedMemoryBytes - placement.Stages.Sum(s => s.PeakBytes);
        if (remaining <= 0) return attempt;
        var scheduled = new char[model.Layers];
        Array.Fill(scheduled, '0');
        bool head = false, changed = false;
        int sourceBytes = job.SourceWeightBytes ?? job.WeightBytes;
        var headGroup = ProjectionRetention.Projections(model, -1, '1', sourceBytes);
        long headBytes = checked(headGroup.Elements * job.WeightBytes);
        var stages = placement.Stages.ToArray();
        for (int i = 0; i < stages.Length; i++)
        {
            var stage = stages[i];
            long capacity = offers.First(o => o.Id == stage.Worker).MemoryBytes;
            long spare = Math.Min(remaining, capacity - stage.PeakBytes);
            if (spare <= 0) continue;
            var choices = new List<(int Layer, char Component, long Bytes, double Benefit)>(checked(2 * stage.Layers.Count));
            for (int layer = stage.Layers.Start; layer < stage.Layers.End; layer++)
            {
                Add(layer, ProjectionRetention.Attention);
                Add(layer, ProjectionRetention.FeedForward);
            }
            choices.Sort(static (l, r) =>
            {
                int order = (r.Benefit / r.Bytes).CompareTo(l.Benefit / l.Bytes);
                if (order != 0) return order;
                order = l.Layer.CompareTo(r.Layer);
                return order != 0 ? order : r.Bytes.CompareTo(l.Bytes);
            });
            long reserve = 0;
            // Each prompt chunk visits the body but only the final prefill chunk
            // visits the head. Compare both packings by repeated bytes avoided.
            bool projects = job.ReturnToEmbedding ? stage.Layers.Start == 0 : stage.Layers.End == model.Layers;
            if (projects && headVisits > 1 && headBytes <= spare)
            {
                double displaced = Pack(spare).Benefit - Pack(spare - headBytes).Benefit;
                if (Savings(headGroup.EncodedBytes, headBytes, headVisits) > Math.Max(0, displaced))
                {
                    head = true;
                    reserve = headBytes;
                }
            }
            reserve += Pack(spare - reserve, true).Bytes;
            if (reserve == 0) continue;
            changed = true;
            remaining -= reserve;
            stages[i] = stage with { PeakBytes = checked(stage.PeakBytes + reserve) };

            void Add(int layer, char component)
            {
                var group = ProjectionRetention.Projections(model, layer, component, sourceBytes);
                long bytes = checked(group.Elements * job.WeightBytes);
                if (bytes <= 0 || bytes > spare) return;
                double benefit = Savings(group.EncodedBytes, bytes, visits);
                if (benefit > 0) choices.Add((layer, component, bytes, benefit));
            }

            (long Bytes, double Benefit) Pack(long budget, bool assign = false)
            {
                long room = budget;
                double savings = 0;
                foreach (var (layer, component, bytes, benefit) in choices)
                {
                    if (bytes > room) continue;
                    room -= bytes;
                    savings += benefit;
                    if (assign) scheduled[layer] = scheduled[layer] == '0' ? component : '1';
                }
                return (budget - room, savings);
            }
        }
        bool reuse = model.Experts is { Stacked: false } && ReserveReaders();
        if (!changed && !reuse) return attempt;
        return new(job with { ResidentProjections = new(new string(scheduled), head) { ExpertReaders = reuse } },
            placement with { Stages = stages });

        // The first pass has to read the encoded matrix either way. Amortize
        // writing the expanded weights and their first cold traversal against
        // later file reads. A compact GGML block needs more visits than BF16.
        static double Savings(long encoded, long resident, long passes) =>
            (passes - 1) * (double)encoded - 2d * resident;

        bool ReserveReaders()
        {
            long total = 0;
            foreach (var stage in stages)
            {
                long bytes = ProjectionRetention.ReaderBytes(model, stage.Layers);
                if (bytes > offers.First(o => o.Id == stage.Worker).MemoryBytes - stage.PeakBytes ||
                    bytes > remaining - total) return false;
                total += bytes;
            }
            for (int i = 0; i < stages.Length; i++)
            {
                var stage = stages[i];
                stages[i] = stage with { PeakBytes = stage.PeakBytes + ProjectionRetention.ReaderBytes(model, stage.Layers) };
            }
            return total > 0;
        }
    }
}
