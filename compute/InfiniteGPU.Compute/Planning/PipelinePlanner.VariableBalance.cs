namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    // A split never includes both endpoints on the same worker. Sum singleton ranges once,
    // including the appropriate embedding and output copies, even for packed gated layers.
    private sealed class VariableWork
    {
        private readonly record struct Prefix(long Stored, long Elements);
        private readonly Prefix[] _totals;
        private readonly long _shared;

        public long Least { get; private set; } = long.MaxValue;

        public VariableWork(TransformerShape model, Workload job)
        {
            _shared = model.SharedWeightBytes;
            _totals = new Prefix[checked(model.Layers + 1)];
            for (int i = 0; i < model.Layers; i++)
            {
                var range = new LayerRange(i, 1);
                long elements = model.LayerElements(range);
                Least = Math.Min(Least, elements);
                _totals[i + 1] = new(checked(_totals[i].Stored + (StoredBytes(model, job, range) - _shared)),
                    checked(_totals[i].Elements + elements));
            }
        }

        public long Stored(LayerRange range) => checked(_totals[range.End].Stored - _totals[range.Start].Stored + _shared);
        public long Elements(int start, int end) => _totals[end].Elements - _totals[start].Elements;
    }

    // An exhausted subset search still has a feasible incumbent. Keep it, then probe the actual
    // cost of moving boundaries. The same estimates and memory checks are used by the exact search.
    private readonly ref struct VariableBalance(TransformerShape model, Workload job, ReadOnlySpan<WorkerOffer> workers,
        ReadOnlySpan<StageTiming> timings, double bandwidth, long frames, int parallel, VariableWork work)
    {
        private readonly ReadOnlySpan<WorkerOffer> _pcs = workers;
        private readonly ReadOnlySpan<StageTiming> _times = timings;

        private PathCost Cost(int i, int start, int end)
        {
            var range = new LayerRange(start, end - start);
            double compute = job.CheckpointActivations || job.PhaseWeights ? _times[i].Execution(model, job, range) :
                _times[i].Fixed + work.Elements(start, end) * _times[i].SecondsPerElement + _times[i].LookupCost(model, range);
            return new(FetchSeconds(model, job, _pcs[i], range, bandwidth, work), compute, compute);
        }

        private bool Feasible(int i, int start, int end) =>
            Fits(model, job, start, end, _pcs[i].MemoryBytes, _pcs[i].CacheLimitBytes);

        internal void Improve(Span<int> counts, double incumbent)
        {
            int n = counts.Length, start = 0;
            double fastest = double.MaxValue;
            PathCost lower = default;
            for (int i = 0; i < n; i++)
            {
                ref readonly var time = ref _times[i];
                fastest = Math.Min(fastest, time.SecondsPerElement);
                double minimum = time.Fixed + work.Least * time.SecondsPerElement;
                lower = lower.Append(0, minimum);
            }
            double chain = lower.Chain + fastest * (work.Elements(0, model.Layers) - n * work.Least);
            lower = new(0, chain, Math.Max(lower.Bottleneck, chain / n));
            if (lower.Total(frames, parallel) >= incumbent) return;

            PathCost current = default;
            for (int i = 0; i < n; i++)
            {
                current = current.Extend(Cost(i, start, start + counts[i]));
                start += counts[i];
            }
            double best = current.Total(frames, parallel);
            // Download and compute have different bottlenecks. A serial decode pays for the sum of
            // all computations, so the first proposal balances only the parallel cold downloads.
            Span<int> proposal = stackalloc int[n];
            double limit = parallel == 1 ? current.Load : Math.Max(current.Load, frames * current.Bottleneck);
            if (limit > 0) BalancePeak(counts, proposal, limit, ref best);
            if (Sweep(counts, ref best, false)) Sweep(counts, ref best, true);
        }

        private double Peak(int i, int start, int end)
        {
            if (parallel == 1) return FetchSeconds(model, job, _pcs[i], new(start, end - start), bandwidth, work);
            var cost = Cost(i, start, end);
            return Math.Max(cost.Load, frames * cost.Chain);
        }

        private void BalancePeak(Span<int> counts, Span<int> proposal, double upper, ref double best)
        {
            double lower = 0;
            while (lower < upper)
            {
                double midpoint = (upper + lower) * .5;
                if (midpoint <= lower || midpoint >= upper) break;
                if (!TryFill(proposal, midpoint, out double peak, out double next))
                {
                    if (next >= upper) break;
                    lower = next;
                    continue;
                }
                upper = peak;
                if (peak == 0) break;
            }
            if (!TryFill(proposal, upper, out _, out _)) return;
            int start = 0;
            PathCost path = default;
            for (int i = 0; i < proposal.Length; i++)
            {
                path = path.Extend(Cost(i, start, start + proposal[i]));
                start += proposal[i];
            }
            double total = path.Total(frames, parallel);
            if (total >= best) return;
            start = 0;
            for (int i = 0; i < proposal.Length; i++)
            {
                if (!Feasible(i, start, start + proposal[i])) return;
                start += proposal[i];
            }
            proposal.CopyTo(counts);
            best = total;
        }

        // Extending a stage never reduces its uncovered bytes or its work. Skip the empty
        // interval between a failed threshold and the next possible increase on any peer.
        private bool TryFill(Span<int> counts, double threshold, out double peak, out double next)
        {
            int start = 0;
            peak = 0;
            next = double.PositiveInfinity;
            for (int i = 0; i + 1 < counts.Length; i++)
            {
                int end = Math.Min(model.Layers - (counts.Length - i - 1), start + _times[i].MaxLayers);
                int low = start, high = end + 1;
                double taken = 0, rejected = double.PositiveInfinity;
                while (low + 1 < high)
                {
                    int mid = low + (high - low) / 2;
                    double amount = Peak(i, start, mid);
                    if (amount <= threshold) (low, taken) = (mid, amount);
                    else (high, rejected) = (mid, amount);
                }
                next = Math.Min(next, rejected);
                if (low == start) return false;
                peak = Math.Max(peak, taken);
                counts[i] = low - start;
                start = low;
            }
            counts[^1] = model.Layers - start;
            if (counts[^1] > _times[^1].MaxLayers) return false;
            double tail = Peak(counts.Length - 1, start, model.Layers);
            if (tail > threshold)
            {
                next = Math.Min(next, tail);
                return false;
            }
            peak = Math.Max(peak, tail);
            return true;
        }

        // At each boundary only two stages change. Prefix and suffix costs are constant for
        // every cut of that pair, and an interval can only need more memory when it grows.
        private bool Sweep(Span<int> counts, ref double best, bool reverse)
        {
            Span<PathCost> outside = stackalloc PathCost[counts.Length + 1];
            int dir = reverse ? -1 : 1;
            int first = reverse ? counts.Length - 2 : 0, last = counts.Length - 2 - first;
            int start = reverse ? 0 : model.Layers;
            PathCost fixedPart = default;
            for (int i = last; i != first; i -= dir)
            {
                int peer = reverse ? i : i + 1;
                int next = start - dir * counts[peer];
                fixedPart = fixedPart.Extend(Cost(peer, Math.Min(next, start), Math.Max(next, start)));
                outside[i - dir] = fixedPart;
                start = next;
            }
            outside[last] = default;
            fixedPart = default;
            start = reverse ? model.Layers - counts[^1] - counts[^2] : 0;
            double initial = best;
            for (int i = first; i >= 0 && i < counts.Length - 1; i += dir)
            {
                int cut = start + counts[i], end = cut + counts[i + 1];
                int low = Math.Max(start + 1, end - _times[i + 1].MaxLayers);
                int high = Math.Min(end - 1, start + _times[i].MaxLayers);
                var other = fixedPart.Extend(outside[i]);
                for (int at = low; at <= high; at++)
                {
                    if (at == cut) continue;
                    var path = other.Extend(Cost(i, start, at)).Extend(Cost(i + 1, at, end));
                    double total = path.Total(frames, parallel);
                    if (total >= best * (1 - 1e-12)) continue;
                    if (at < cut && !Feasible(i + 1, at, end)) continue;
                    if (at > cut && !Feasible(i, start, at)) break;
                    best = total;
                    cut = at;
                }
                counts[i] = cut - start;
                counts[i + 1] = end - cut;
                fixedPart = fixedPart.Extend(reverse ? Cost(i + 1, cut, end) : Cost(i, start, cut));
                start = reverse && i > 0 ? start - counts[i - 1] : cut;
            }
            return best < initial;
        }
    }
}
