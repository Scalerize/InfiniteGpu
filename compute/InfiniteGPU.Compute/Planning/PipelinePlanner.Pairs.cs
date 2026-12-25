namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    private sealed partial class PlacementSearch
    {
        private bool Pairs(int[] prior, ref PipelinePlacement? best)
        {
            double estimate = best?.ProjectedSeconds ?? double.PositiveInfinity;
            int left = -1, right = -1, cut = 0;
            double leadTime = 0, peerTime = 0, bottleneck = double.PositiveInfinity;
            int layers = model.Layers;
            bool mixed = VariableFetch(model, job);
            var changes = mixed ? LayerChanges() : [];
            Span<int> points = stackalloc int[10]; // capacity endpoints, four cache edges, two crossings
            for (int i = 0; i < workers.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (prior[i] >= 0) continue;
                int end = capacities.Available(workers[i], true, false);
                if (end == 0) continue;
                var first = Timing(i, i, true, false);
                for (int j = 0; j < workers.Count; j++)
                {
                    if (i == j || prior[j] >= 0 && prior[j] != i) continue;
                    int start = layers - capacities.Available(workers[j], false, true);
                    if (start > end) continue;
                    var last = Timing(i, j, false, true);
                    var profile = new PairTiming(model, job, options.BandwidthWeight, workers[i], workers[j], first, last, mixed);
                    int n = 0;
                    // Replay, reload and per-layer address costs can jump between cache edges.
                    // Compare every feasible cut if any such cost is present.
                    if (!job.CheckpointActivations && !job.PhaseWeights && model.LookupBytes == 0 &&
                        end - start > points.Length + changes.Length)
                    {
                        if (profile.LowerBound(start, end).Total(frames, _parallel) > estimate * (1 + 1e-12))
                        {
                            if (--_steps < 0) break;
                            continue;
                        }
                        n = profile.Candidates(points, start, end);
                    }
                    int length = n == 0 ? end - start + 1 : n + changes.Length;
                    for (int index = 0; index < length; index++)
                    {
                        int k = n == 0 ? start + index : index < n ? points[index] : changes[index - n];
                        if (k < start || k > end) continue;
                        if (--_steps < 0) break;
                        var (a, b) = profile.Compute(k);
                        var (x, y) = profile.Load(k);
                        var cost = new PathCost(Math.Max(x, y), a + b, Math.Max(a, b));
                        double total = cost.Total(frames, _parallel);
                        // For one dependent stream, identical warm peers can tie for every cut.
                        // Prefer the lowest per-worker service time without penalizing a faster solo plan.
                        bool tiedPair = cut != 0 && Math.Abs(total - estimate) <= 1e-12 * estimate;
                        if (tiedPair ? cost.Bottleneck > bottleneck : total >= estimate) continue;
                        // The slower parallel download can mask a warm interval on the other PC.
                        // Break time and peak ties by the cumulative bytes on both links.
                        if (tiedPair && cost.Bottleneck == bottleneck &&
                            Download(i, j, k) >= Download(left, right, cut)) continue;
                        estimate = total;
                        bottleneck = cost.Bottleneck;
                        (left, right, cut) = (i, j, k);
                        (leadTime, peerTime) = (a + x / frames, b + y / frames);
                    }
                    if (_steps < 0) break;
                }
                if (_steps < 0) break;
            }
            if (cut > 0)
            {
                var a = new LayerRange(0, cut);
                var b = new LayerRange(cut, layers - cut);
                best = new([new(workers[left].Id, a, Footprint(model, job, a), leadTime),
                    new(workers[right].Id, b, Footprint(model, job, b), peerTime)], estimate);
            }
            return _steps >= 0;

            UInt128 Download(int first, int last, int end) =>
                TransferBytes(model, job, workers[first], new(0, end), frames) +
                TransferBytes(model, job, workers[last], new(end, layers - end), frames);
        }

        // Moving the cut only changes ownership of interior layers. Endpoint costs are fixed.
        // Discover the changes in compute or storage cost once for all pairs, including GGUF.
        private int[] LayerChanges()
        {
            if (model.Layers <= 12) return [];
            List<int>? changes = null;
            (long, long) previous = default;
            for (int i = 1; i < model.Layers - 1; i++)
            {
                var layer = new LayerRange(i, 1);
                var next = (model.LayerElements(layer), StoredBytes(model, job, layer));
                if (i > 1 && previous != next) (changes ??= []).Add(i);
                previous = next;
            }
            return changes?.ToArray() ?? [];
        }
    }

    /// <summary>Between successive changes in layer cost or cache coverage, each service and
    /// download time is affine in the cut. For two workers the bottleneck is either their sum
    /// (one sequence) or their maximum. The sum is affine and each maximum can switch sides once.
    /// Hence only interval edges and the integers around the two crossings can minimize total time.</summary>
    private readonly struct PairTiming(TransformerShape model, Workload job, double bandwidth,
        WorkerOffer a, WorkerOffer b, StageTiming first, StageTiming last, bool mixed)
    {
        internal (double A, double B) Compute(int cut) =>
            (first.Execution(model, job, new(0, cut)), last.Execution(model, job, new(cut, model.Layers - cut)));

        internal PathCost At(int cut)
        {
            var (left, right) = Compute(cut);
            var (a, b) = Load(cut);
            return new(Math.Max(a, b), left + right, Math.Max(left, right));
        }

        internal (double A, double B) Load(int cut) => mixed
            ? (FetchSeconds(model, job, a, new(0, cut), bandwidth),
                FetchSeconds(model, job, b, new(cut, model.Layers - cut), bandwidth))
            : (first.Startup(0, cut), last.Startup(cut, model.Layers - cut));

        internal PathCost LowerBound(int low, int high)
        {
            var left = Compute(low);
            var right = Compute(high);
            double sum = Math.Min(left.A + left.B, right.A + right.B);
            return new(Math.Max(Load(low).A, Load(high).B), sum, Math.Max(sum / 2, Math.Max(left.A, right.B)));
        }

        internal int Candidates(Span<int> points, int low, int high)
        {
            points[0] = low;
            points[1] = high;
            int count = 2;
            if (first.WarmStart != first.WarmEnd && !a.Cached)
            {
                points[count++] = first.WarmStart;
                points[count++] = first.WarmEnd;
            }
            if (last.WarmStart != last.WarmEnd && !b.Cached)
            {
                points[count++] = last.WarmStart;
                points[count++] = last.WarmEnd;
            }
            int balance = Crossing(low, high, false);
            points[count++] = balance;
            points[count++] = balance - 1;
            if (!a.Cached || !b.Cached)
            {
                int fetch = Crossing(low, high, true);
                points[count++] = fetch;
                points[count++] = fetch - 1;
            }
            return count;
        }

        private int Crossing(int low, int high, bool load)
        {
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                var (x, y) = load ? Load(mid) : Compute(mid);
                if (x >= y) high = mid;
                else low = mid + 1;
            }
            return low;
        }
    }
}
