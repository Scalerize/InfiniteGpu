namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    // Mixed quantization, convolution and recurrent layers invalidate the uniform middle-layer assumption.
    // Keep the ordinary fast path. For a heterogeneous layout this bound is only a way to rank offers.
    private static bool Variable(TransformerShape model) => model.Storage != null || model.Gated != null ||
        model.Delta != null || model.Hybrid != null ||
        model.SlidingWindow > 0 && (model.WindowPattern != null || model.FirstWindowLayer > 0);

    private static bool Fits(TransformerShape shape, Workload job, int start, int end, long memory, long disk)
    {
        if (start >= end) return false;
        var range = new LayerRange(start, end - start);
        return Footprint(shape, job, range) <= memory && DiskBytes(shape, job, range) <= disk;
    }

    private static int MaximumInterior(TransformerShape shape, Workload job, long memory, long disk)
    {
        int begin = 1, best = 0;
        for (int end = 2; end < shape.Layers; end++)
        {
            while (begin < end && !Fits(shape, job, begin, end, memory, disk)) begin++;
            best = Math.Max(best, end - begin);
        }
        return best;
    }

    // Try the timing proposal first. If one of its exact ranges is too large, recover a complete
    // path through reachable boundaries. Each worker may own one non-empty interval. Extending an
    // interior range never lowers its storage or peak, so the end cursor only advances.
    private static bool FitVariableRanges(TransformerShape model, Workload job, ReadOnlySpan<WorkerOffer> workers,
        Span<int> counts)
    {
        int cursor = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            if (!Fits(model, job, cursor, cursor + counts[i], workers[i].MemoryBytes, workers[i].CacheLimitBytes))
                return RecoverRanges(model, job, workers, counts);
            cursor += counts[i];
        }
        return cursor == model.Layers;
    }

    private static bool RecoverRanges(TransformerShape model, Workload job, ReadOnlySpan<WorkerOffer> workers,
        Span<int> counts)
    {
        int layers = model.Layers;
        var from = new int[workers.Length][];
        int furthest = 0;
        for (int i = 0; i < workers.Length; i++)
        {
            bool last = i == workers.Length - 1;
            var worker = workers[i];
            int upper = layers - (workers.Length - i - 1);
            var prior = from[i] = new int[upper + 1];
            int end = i;
            for (int start = i; start <= furthest; start++)
            {
                if (i > 0 && from[i - 1][start] == 0) continue;
                if (last)
                {
                    if (!Fits(model, job, start, layers, worker.MemoryBytes, worker.CacheLimitBytes)) continue;
                    prior[layers] = start + 1;
                    end = layers;
                    break;
                }
                end = Math.Max(end, start);
                while (end < upper && Fits(model, job, start, end + 1, worker.MemoryBytes, worker.CacheLimitBytes))
                    prior[++end] = start + 1;
                if (end == upper) break;
            }
            if (end <= i || last && end != layers) return false;
            furthest = end;
        }

        for (int i = workers.Length - 1, at = layers; i >= 0; i--)
        {
            int start = from[i][at] - 1;
            if (start < 0 || start >= at) return false;
            counts[i] = at - start;
            at = start;
        }
        return true;
    }
}
