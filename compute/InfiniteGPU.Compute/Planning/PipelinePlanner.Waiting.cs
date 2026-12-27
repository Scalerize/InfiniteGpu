namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    private static int LayerCapacity(TransformerShape model, Workload job, long memory, long disk, bool first, bool last)
    {
        if (!first && !last && Variable(model)) return MaximumInterior(model, job, memory, disk);
        int lo = 0, hi = model.Layers - (first || last ? 1 : 2);
        while (lo < hi)
        {
            int count = lo + (hi - lo + 1) / 2;
            var range = new LayerRange(first ? 0 : last ? model.Layers - count : 1, count);
            if (Footprint(model, job, range) <= memory && DiskBytes(model, job, range) <= disk) lo = count;
            else hi = count - 1;
        }
        return lo;
    }

    /// <summary>No worker is reserved until the dispatcher has a complete cohort. Advertise the
    /// smallest feasible peak for the requested layer count, without inventing machine profiles.</summary>
    public static StagePlacement[] WaitingStages(TransformerShape model, Workload job,
        IReadOnlyList<WorkerOffer> observed, int requested, int maximum)
    {
        model.Validate();
        job.Validate(model);
        int limit = Math.Min(model.Layers, maximum);
        if (requested > model.Layers && requested <= maximum && Cluster.TensorTraining.Supports(model, job) &&
            requested <= TensorSlice.MaximumRanks(model))
        {
            var pending = new StagePlacement[requested];
            var estimate = job with { MatrixWorkspaceBytes = 0 };
            foreach (var range in EqualSlices(model, requested))
                pending[range.Slice!.Index] = new(string.Empty, range, Footprint(model, estimate, range), 0);
            return pending;
        }
        if (requested < 0 || requested > limit || limit < 1) throw new ArgumentOutOfRangeException(nameof(requested));
        var all = new LayerRange(0, model.Layers);
        int count = requested;
        if (count == 0)
        {
            count = 1;
            if (limit > 1 && observed.Count > 0)
            {
                int first = Most(true, false), last = Most(false, true), middle = Most(false, false);
                int rest = Math.Max(0, model.Layers - first - last);
                count = Math.Min(limit, 2 + (rest == 0 ? 0 : middle == 0 ? limit - 2 : (rest - 1) / middle + 1));
            }
        }
        if (count == 1) return [new(string.Empty, all, Footprint(model, job, all), 0)];

        long low = 0, high = Math.Max(Footprint(model, job, all),
            Math.Max(Footprint(model, job, new(0, model.Layers - 1)), Footprint(model, job, new(1, model.Layers - 1))));
        var stages = new StagePlacement[count];
        while (low < high)
        {
            long mid = low + (high - low) / 2;
            if (Divide(mid, false)) high = mid;
            else low = mid + 1;
        }
        if (!Divide(high, true)) throw new InvalidOperationException("Incomplete decoder layout.");
        return stages;

        int Most(bool first, bool last) => observed.Max(o =>
            LayerCapacity(model, job, o.MemoryBytes, o.CacheLimitBytes, first, last));

        // At a common peak the furthest reachable cut leaves the lightest possible suffix.
        // Counting the cheapest interior block several times can hide large recurrent layers.
        bool Divide(long peak, bool materialize)
        {
            int start = 0;
            for (int i = 0; i < count; i++)
            {
                int end = model.Layers - (count - i - 1);
                int lo = start, hi = end;
                while (lo < hi)
                {
                    int to = lo + (hi - lo + 1) / 2;
                    if (Footprint(model, job, new(start, to - start)) <= peak) lo = to;
                    else hi = to - 1;
                }
                if (lo == start || i == count - 1 && lo != model.Layers) return false;
                if (materialize)
                {
                    var range = new LayerRange(start, lo - start);
                    stages[i] = new(string.Empty, range, Footprint(model, job, range), 0);
                }
                start = lo;
            }
            return true;
        }
    }
}
