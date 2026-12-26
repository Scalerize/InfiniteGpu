namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    private sealed partial class TensorPlacement
    {
        private int _remaining = options.SearchSteps;

        // A tight disk can force a different head distribution from the throughput optimum.
        // For each possible number of assigned KV groups, retain the largest number of
        // intermediate channels the same workers can still hold. This is exact for whole
        // KV groups with a local vocabulary and independent per-worker memory limits.
        private void SearchHeads(WorkerOffer[] candidates, int count)
        {
            var grid = HeadGrid.For(model, Math.Min(1, model.Heads), _storage.Alignment);
            if (grid.Units > 1024) return;
            int columns = grid.Units + 1;
            if ((long)columns * count > _remaining) return;
            var choices = new int[columns * count];
            var workers = new WorkerOffer[count];
            var ordered = new WorkerOffer[count];
            var allocated = new int[count];
            Span<long> prior = stackalloc long[columns];
            Span<long> next = stackalloc long[columns];
            Span<double> rates = stackalloc double[count];
            Span<int> heads = stackalloc int[count];
            for (int minimum = splitVocabulary && grid.Units >= count ? 1 : 0; minimum >= 0; minimum--)
            for (int lead = 0; lead < candidates.Length && _remaining > 0; lead++)
            {
                ct.ThrowIfCancellationRequested();
                if (!SelectWorkers(candidates, lead, grid, workers)) continue;
                if (minimum > 0 && TrySaturatedHeads(workers, grid)) return;
                long goal = splitVocabulary ? Projections * model.Layers * model.Expansion + model.Vocabulary :
                    model.Expansion / grid.NeuronStep;
                prior.Fill(-1);
                prior[0] = 0;
                // Build the suffix first. The leader can reuse its vocabulary on disk, so
                // trading a head there for one on a peer can change the feasible row count.
                for (int i = count - 1; i > 0; --i)
                {
                    if ((_remaining -= columns) < 0) return;
                    int maximum = i == count - 1 ? 0 : columns - 1;
                    next.Fill(-1);
                    for (int h = minimum; h < columns; ++h)
                    {
                        var slice = ProbeHeads(grid, i, count, h);
                        long capacity = Limit(slice, workers[i]);
                        if (capacity == 0) break;
                        if ((_remaining -= Math.Min(maximum + 1, columns - h)) < 0) return;
                        for (int j = 0; j <= maximum && j + h < columns; ++j)
                        {
                            if (prior[j] < 0) continue;
                            long channels = prior[j] + capacity;
                            if (channels <= next[j + h]) continue;
                            next[j + h] = channels;
                            choices[i * columns + j + h] = h;
                        }
                    }
                    var swap = next;
                    next = prior;
                    prior = swap;
                    if (prior.IndexOfAnyExcept(-1) < 0) break;
                }
                for (int h = Math.Min(1, grid.Units); h <= grid.Units && _remaining > 0; ++h)
                {
                    int remaining = grid.Units - h;
                    if (prior[remaining] < 0) continue;
                    var first = ProbeHeads(grid, 0, count, h);
                    long capacity = Limit(first, workers[0]);
                    if (capacity <= 0) break;
                    if (prior[remaining] + capacity < goal) continue;
                    allocated[0] = h;
                    for (int w = 1; w < count; ++w)
                    {
                        allocated[w] = choices[w * columns + remaining];
                        remaining -= allocated[w];
                    }
                    workers.CopyTo(ordered, 0);
                    OrderRanks(ordered, allocated, heads, rates);
                    if (splitVocabulary) FitJoint(ordered, grid, heads, rates);
                    else FitNeurons(ordered, grid, heads, rates);
                    if (_best != null) return;
                }

                long Limit(TensorSlice head, WorkerOffer worker) =>
                    splitVocabulary ? JointLimit(head, worker, goal) : NeuronLimit(head, worker);
            }
        }

        private TensorSlice ProbeHeads(HeadGrid grid, int i, int count, int heads) => heads == 0
            ? new(i, count, model.Heads, 0, model.KeyValueHeads, 0, 0, grid.NeuronStep)
            : grid.Slice(i, count, 0, 0, heads);

        private bool SelectWorkers(WorkerOffer[] candidates, int leader, HeadGrid grid, WorkerOffer[] workers)
        {
            var first = ProbeHeads(grid, 0, workers.Length, Math.Min(1, grid.Units));
            if (NeuronLimit(first, candidates[leader]) == 0) return false;
            workers[0] = candidates[leader];
            int cursor = 1;
            var peer = ProbeHeads(grid, 1, workers.Length, 0);
            for (int i = 0; i < candidates.Length && cursor < workers.Length; i++)
                if (i != leader && NeuronLimit(peer, candidates[i]) > 0)
                    workers[cursor++] = candidates[i];
            return cursor == workers.Length;
        }

        // The wire contract places all FFN-only peers after the last attention interval.
        private static void OrderRanks(WorkerOffer[] workers, int[] allocated, Span<int> heads, Span<double> rates)
        {
            int next = 1;
            for (int i = 1; i < workers.Length; ++i)
            {
                if (allocated[i] == 0) continue;
                (workers[next], workers[i]) = (workers[i], workers[next]);
                (allocated[next], allocated[i]) = (allocated[i], allocated[next]);
                next++;
            }
            allocated.CopyTo(heads);
            for (int i = 0; i < workers.Length; i++) rates[i] = workers[i].ComputeBytesPerSecond;
        }
    }
}
