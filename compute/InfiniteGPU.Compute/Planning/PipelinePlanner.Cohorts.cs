using System.Numerics;

namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    // Mixed encodings can put the only large operation in the middle of the model. In that case
    // swapping an endpoint or rebalancing a fixed order is not sufficient. Search only after the
    // ordinary timing proposals have all failed, and keep the dispatch transaction bounded.
    private sealed class CohortSearch(TransformerShape model, Workload job, WorkerOffer[] workers,
        RoleCapacities capacities, int steps, CancellationToken ct)
    {
        private readonly HashSet<(int Start, int Left, BigInteger Used)> _visited = [];
        private readonly BigInteger[] _bits = Enumerable.Range(0, workers.Length)
            .Select(static i => BigInteger.One << i).ToArray();

        internal bool CanCover()
        {
            for (int i = 0; i < model.Layers; i++)
            {
                ct.ThrowIfCancellationRequested();
                var range = new LayerRange(i, 1);
                long memory = Footprint(model, job, range), cache = DiskBytes(model, job, range);
                if (!workers.Any(w => w.MemoryBytes >= memory && w.CacheLimitBytes >= cache)) return false;
            }
            return true;
        }

        internal bool Arrange(Span<WorkerOffer> result)
        {
            if (steps <= 0 || capacities.Select(workers, result.Length) == null) return false;
            return Assign(result, 0, BigInteger.Zero);
        }

        private bool Assign(Span<WorkerOffer> remaining, int start, BigInteger used)
        {
            ct.ThrowIfCancellationRequested();
            if (steps <= 0 || !_visited.Add((start, remaining.Length, used))) return false;
            bool first = start == 0, last = remaining.Length == 1;
            int maximum = 0;
            for (int i = 0; i < workers.Length; i++)
                if ((used & _bits[i]).IsZero)
                    maximum = Math.Max(maximum, capacities.Available(workers[i], first, last));

            int furthest = Math.Min(start + maximum, model.Layers - remaining.Length + 1);
            for (int end = furthest; end >= (last ? model.Layers : start + 1); end--)
            {
                if (--steps < 0) return false;
                var range = new LayerRange(start, end - start);
                long memory = Footprint(model, job, range), cache = DiskBytes(model, job, range);
                long smallestDisk = 0;
                // Workers are sorted by increasing memory then disk. If a smaller worker fits
                // both budgets, retaining the stronger worker can only help the suffix.
                for (int i = 0; i < workers.Length; i++)
                {
                    var worker = workers[i];
                    if (worker.MemoryBytes < memory || worker.CacheLimitBytes < cache ||
                        smallestDisk > 0 && worker.CacheLimitBytes >= smallestDisk || !(used & _bits[i]).IsZero)
                        continue;
                    remaining[0] = worker;
                    if (last || Assign(remaining[1..], end, used | _bits[i])) return true;
                    if (steps <= 0) return false;
                    smallestDisk = worker.CacheLimitBytes;
                }
            }
            return false;
        }
    }
}
