using System.Numerics;
using System.Runtime.InteropServices;

namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    /// <summary>
    /// Subset dynamic programming over every cut and participant count in one traversal.
    /// All calls in the decoder travel via the leader. A suffix therefore only depends on the
    /// chosen leader, the set of occupied PCs and the next layer. Within a state, keep the
    /// non-dominated load, latency and throughput alternatives until the suffix is known.
    /// </summary>
    private sealed partial class PlacementSearch(TransformerShape model, Workload job, IReadOnlyList<WorkerOffer> workers,
        RoleCapacities capacities, PlacementOptions options, int requested, int limit, long frames, CancellationToken ct)
    {
        private readonly record struct Prefix(BigInteger Occupied, int Leader, int End);
        private readonly record struct Step(PathCost Cost, int Worker, LayerRange Layers, double Service, Label? Parent);

        private sealed class Label(Step path, Label? alternative)
        {
            public Step Path = path;
            public Label? Alternative = alternative;
        }

        private readonly record struct Reach(int First, int Middle, int Last);
        private readonly record struct Latencies(double Middle, double Last, double Lookup = 0);
        private readonly record struct Rates(StageTiming Middle, StageTiming Last);
        private readonly record struct Suffix(int Depth, PathCost Cost);
        private sealed record Routes(Latencies Minimum, Latencies[] Peers, Suffix[] Bounds);
        private readonly record struct Bound(double Element, double Terminal, double Head, double Fetch);
        private readonly record struct Profile(long Memory, long Disk, double Compute, double Link,
            double RoundTrip, bool Cached, LayerRange? Warm);
        private readonly int _parallel = Parallelism(job, options);
        private int _steps = options.SearchSteps;

        // A successful traversal proves optimality under the timing model, including infeasibility.
        // On a very diverse fleet the state space can be exponential. Keep any complete plan already
        // found and let the large-fleet planner use the same observations and capacity tables.
        public bool Solve(ref PipelinePlacement? best)
        {
            if (_steps == 0) return false;
            var prior = EquivalentWorkers(out int classes);
            if ((long)classes * (classes - 1) > _steps) return false;
            int maxStages = requested == 0 ? limit : requested;
            // Do not allocate an exponential frontier if the second depth alone would already
            // consume its budget. Pairs remain tractable using the change in slope of each cost term.
            long cuts = model.Layers - Math.Max(2, requested) + 1L;
            long firstCuts = Math.Min(capacities.First, cuts) - capacities.EarliestEnd(maxStages - 1) + 1;
            long secondCuts = capacities.Middle + (requested == 0 ? 1L : 0L);
            bool wide = classes > 2 && cuts > 1 && Math.Min(cuts * (cuts + 1) / 2, firstCuts * secondCuts) >
                _steps / (classes * (classes - 1));
            if (maxStages == 2 || wide)
            {
                if (requested <= 2 && !Pairs(prior, ref best)) return false;
                return maxStages == 2;
            }
            var bit = Enumerable.Range(0, workers.Count).Select(static i => BigInteger.One << i).ToArray();
            var states = new Dictionary<Prefix, Label?>
            {
                [new(BigInteger.Zero, -1, 0)] = new(default, null)
            };
            var next = new Dictionary<Prefix, Label?>();
            var reach = workers.Select(pc => new Reach(capacities.Available(pc, true, false),
                capacities.Available(pc, false, false), capacities.Available(pc, false, true))).ToArray();
            if (requested > 2)
            {
                // A feasible upper bound makes it possible to discard expensive prefixes even
                // before the first full path reaches the last layer.
                var fastest = workers.OrderByDescending(w => w.ComputeBytesPerSecond).ToArray();
                if (capacities.Select(fastest, requested) is { } seed)
                    Balance(model, job, seed, options, frames, capacities, ref best);
            }
            var lower = LowerBound(maxStages);
            // The interval changes on every transition. Device rates and leader-to-peer
            // transfers do not. Keep one row per leader actually reached by the frontier.
            bool cacheBounds = (long)classes * model.Layers <= _steps;
            var routes = new Routes?[workers.Count];
            var rates = new Rates[workers.Count];
            for (int i = 0; i < rates.Length; i++)
            {
                var pc = workers[i];
                rates[i] = new(StageTiming.For(model, job, pc, model.Layers, false, false, options, 0, frames),
                    StageTiming.For(model, job, pc, model.Layers, false, true, options, 0, frames));
            }
            bool mixed = VariableFetch(model, job);
            bool trackBottleneck = frames > 1 && _parallel > 1;
            for (int depth = 1; depth <= maxStages && states.Count > 0; depth++)
            {
                next.Clear();
                bool first = depth == 1, finish = !first && (requested == 0 || depth == requested);
                int maxEnd = model.Layers - Math.Max(1, requested - depth);
                int minEnd = depth == maxStages ? 1 : capacities.EarliestEnd(maxStages - depth);
                foreach (var (prefix, labels) in states)
                {
                    ct.ThrowIfCancellationRequested();
                    int start = prefix.End;
                    for (int i = 0; i < workers.Count; i++)
                    {
                        if (!(prefix.Occupied & bit[i]).IsZero ||
                            prior[i] >= 0 && (prefix.Occupied & bit[prior[i]]).IsZero) continue;
                        var pc = workers[i];
                        int lead = first ? i : prefix.Leader;
                        if (first && reach[i].First == 0) continue;
                        var row = routes[lead] ??= Transfers(lead, prior, cacheBounds);
                        var wire = row.Peers[i];
                        var occupied = prefix.Occupied | bit[i];
                        if (finish && reach[i].Last >= model.Layers - start)
                        {
                            var timing = rates[i].Last.WithWire(wire.Last, wire.Lookup);
                            var range = new LayerRange(start, model.Layers - start);
                            double compute = timing.Execution(model, job, range);
                            double fetch = mixed ? FetchSeconds(model, job, pc, range, options.BandwidthWeight)
                                : timing.Startup(start, range.Count);
                            for (var label = labels; label != null; label = label.Alternative)
                            {
                                if (--_steps < 0) return false;
                                var total = label.Path.Cost.Append(fetch, compute);
                                double estimate = total.Total(frames, _parallel);
                                if (best != null && estimate >= best.ProjectedSeconds) continue;
                                best = Reconstruct(new(total, i, range, compute + fetch / frames, label), depth, estimate);
                            }
                        }
                        if (depth == maxStages) continue;
                        int end = Math.Min(maxEnd, start + (first ? reach[i].First : reach[i].Middle));
                        int begin = Math.Max(start + 1, minEnd);
                        if (end < begin) continue;
                        var interior = first ? Timing(lead, i, true, false) : rates[i].Middle.WithWire(wire.Middle, wire.Lookup);
                        for (int to = begin; to <= end; to++)
                        {
                            if (mixed && !first &&
                                !Fits(model, job, start, to, pc.MemoryBytes, pc.CacheLimitBytes)) break;
                            var range = new LayerRange(start, to - start);
                            double compute = interior.Execution(model, job, range);
                            double fetch = mixed ? FetchSeconds(model, job, pc, range, options.BandwidthWeight)
                                : interior.Startup(start, range.Count);
                            var suffix = best == null ? default : SuffixCost(lower, row, to, depth, maxStages);
                            for (var parent = labels; parent != null; parent = parent.Alternative)
                            {
                                if (--_steps < 0) return false;
                                var cost = parent.Path.Cost.Append(fetch, compute);
                                if (best != null && cost.Extend(suffix).Total(frames, _parallel) >= best.ProjectedSeconds) continue;
                                var key = new Prefix(occupied, lead, to);
                                ref var head = ref CollectionsMarshal.GetValueRefOrAddDefault(next, key, out _);
                                Keep(ref head, new(cost, i, range, compute + fetch / frames, parent), trackBottleneck);
                            }
                        }
                    }
                }
                (states, next) = (next, states);
            }
            return true;
        }

        private StageTiming Timing(int leader, int index, bool first, bool last)
        {
            var pc = workers[index];
            double lookup = 0;
            double transfer = first ? 0 : options.WireSeconds(workers[leader], pc, model, job, last, frames, out lookup);
            return StageTiming.For(model, job, pc, model.Layers, first, last, options, 0, frames).WithWire(transfer, lookup);
        }

        // Two PCs with identical capacities, link metrics and cached intervals are interchangeable
        // only in the absence of measurements for individual routes. Consume replicas in input order.
        private int[] EquivalentWorkers(out int classes)
        {
            var prior = new int[workers.Count];
            Array.Fill(prior, -1);
            classes = workers.Count;
            if (options.ObservedLink != null) return prior;
            var latest = new Dictionary<Profile, int>();
            for (int i = 0; i < workers.Count; i++)
            {
                var pc = workers[i];
                var profile = new Profile(pc.MemoryBytes, pc.CacheLimitBytes, pc.ComputeBytesPerSecond,
                    pc.LinkBytesPerSecond, pc.RoundTripSeconds, pc.Cached, pc.CachedRange);
                if (latest.TryGetValue(profile, out int index)) prior[i] = index;
                latest[profile] = i;
            }
            classes = latest.Count;
            return prior;
        }

        // Only the next depth is writable. No descendant can refer to an alternative
        // discarded there, so its slot can hold the new non-dominated path immediately.
        private static void Keep(ref Label? head, in Step candidate, bool trackBottleneck)
        {
            Label? previous = null, reusable = null;
            for (var item = head; item != null; item = item.Alternative)
            {
                if (item.Path.Cost.Dominates(candidate.Cost, trackBottleneck)) return;
                if (!candidate.Cost.Dominates(item.Path.Cost, trackBottleneck))
                {
                    previous = item;
                    continue;
                }
                if (previous == null) head = item.Alternative;
                else previous.Alternative = item.Alternative;
                reusable = item;
            }
            if (reusable == null) head = new(candidate, head);
            else
            {
                reusable.Path = candidate;
                reusable.Alternative = head;
                head = reusable;
            }
        }

        private Bound LowerBound(int maxStages)
        {
            double best = workers.Max(w => w.ComputeBytesPerSecond);
            double projection = job.WeightBytes * (job.Training ? 3.0 : 1) / best;
            double rate = StageTiming.LayerRate(model, job, options, frames, projection);
            double fetch = workers.Any(w => w.Cached || w.CachedRange != null) ? 0 :
                options.BandwidthWeight / (workers.Max(w => w.LinkBytesPerSecond) * (maxStages - 1));
            return new(rate, model.LayerElements(new(model.Layers - 1, 1)) * rate,
                job.ReturnToEmbedding ? 0 : model.EmbeddingElements * projection, fetch);
        }

        private Routes Transfers(int lead, int[] prior, bool cacheBounds)
        {
            double middle = double.PositiveInfinity, last = double.PositiveInfinity;
            var peers = new Latencies[workers.Count];
            for (int i = 0; i < workers.Count; i++)
            {
                if (i == lead) continue;
                if (prior[i] >= 0 && prior[i] != lead)
                {
                    peers[i] = peers[prior[i]];
                    continue;
                }
                double transfer = options.WireSeconds(workers[lead], workers[i], model, job, false, frames, out double lookup);
                var edge = peers[i] = new(transfer, options.WireSeconds(workers[lead], workers[i], model, job, true, frames), lookup);
                middle = Math.Min(middle, edge.Middle);
                last = Math.Min(last, edge.Last);
            }
            return new(new(middle, last), peers, cacheBounds ? new Suffix[model.Layers] : []);
        }

        private PathCost SuffixCost(Bound rate, Routes row, int from, int depth, int maxStages)
        {
            if (row.Bounds.Length == 0) return LowerSuffix(rate, row.Minimum, from, depth, maxStages);
            ref var suffix = ref row.Bounds[from];
            if (suffix.Depth != depth)
                suffix = new(depth, LowerSuffix(rate, row.Minimum, from, depth, maxStages));
            return suffix.Cost;
        }

        private PathCost LowerSuffix(Bound rate, Latencies wire, int from, int depth, int maxStages)
        {
            // Relax capacity, cache and distinct-worker constraints. Even the fastest possible
            // remaining devices cannot be faster than this optimistic suffix.
            int layers = model.Layers - from;
            int remaining = Math.Min(layers, maxStages - depth);
            double total = model.LayerElements(new(from, layers)) * rate.Element + rate.Head + wire.Last +
                Math.Max(0, requested - depth - 1) * wire.Middle;
            double cold = rate.Fetch == 0 ? 0 : rate.Fetch * StoredBytes(model, job, new(from, layers));
            return new(cold, total, Math.Max(total / remaining, rate.Terminal + rate.Head + wire.Last));
        }

        private PipelinePlacement Reconstruct(Step path, int count, double estimate)
        {
            var stages = new StagePlacement[count];
            for (int i = count - 1; i >= 0; i--)
            {
                stages[i] = new(workers[path.Worker].Id, path.Layers, Footprint(model, job, path.Layers), path.Service);
                path = path.Parent!.Path;
            }
            return new(stages, estimate);
        }
    }
}
