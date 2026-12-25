using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    private static WeightPhasePlan.Traffic Reload(TransformerShape model, Workload job, LayerRange range, long capacity)
    {
        long space = capacity - ScratchBytes(model, job, range);
        return space < StoredBytes(model, job, range)
            ? WeightPhasePlan.Reload(model, job, range, space) : default;
    }

    // A block has a fixed compute cost and possibly a download cost. The vocabulary and
    // normalizer live only at endpoints. The one varying term is intersection with a warm shard.
    private readonly record struct StageTiming(int MaxLayers, double Fixed, double Compute,
        double FixedFetch, double Fetch, int WarmStart, int WarmEnd, double SecondsPerElement, long Capacity)
    {
        private long DiskCapacity { get; init; }
        private double ReloadRate { get; init; }
        private double RequestSeconds { get; init; }
        private double LookupSeconds { get; init; }

        // Keep the search lower bound and the scored path on the same number of matrix reads.
        // Source keys and values are projected once per encoder chunk, not once per generated
        // token. Relative attention can have an inner projection width unlike the input width.
        public static double LayerRate(TransformerShape model, Workload job, PlacementOptions options, long frames,
            double projection)
        {
            if (model.CrossAttention == null) return projection;
            var source = SourceTransfer.For(model.CrossAttention, job.ChunkTokens, options.InferenceSequences);
            double portion = 2.0 * model.Width * model.KeyValueWidth / model.BlockElements;
            return projection * (1 + portion * ((double)source.Calls / frames - 1));
        }

        public static StageTiming For(TransformerShape model, Workload job, WorkerOffer worker, int maxLayers,
            bool first, bool last, PlacementOptions options, double transfer, long frames)
        {
            double bandwidthWeight = options.BandwidthWeight;
            double projectionSeconds = job.WeightBytes * (job.Training ? 3.0 : 1) / worker.ComputeBytesPerSecond;
            double computeSecondsPerElement = LayerRate(model, job, options, frames, projectionSeconds);
            double multiplier = worker.Cached ? 0 : (job.SourceWeightBytes ?? job.WeightBytes) *
                bandwidthWeight / worker.LinkBytesPerSecond;
            var projection = job.ReturnToEmbedding ? first : last;
            var cache = worker.CachedRange;
            bool fetchEmbedding = first && cache?.Start != 0;
            bool fetchEnd = last && cache?.End != model.Layers;
            bool fetchProjection = fetchEnd && !job.ReturnToEmbedding && !(first && model.Tied);
            int copies = (fetchEmbedding ? 1 : 0) + (fetchProjection ? 1 : 0);
            long leaderBytes = checked((fetchEmbedding && !worker.Cached ? job.LeaderTokenizerFileBytes : 0) +
                (first ? job.LeaderMediaFileBytes : 0));
            double vocabulary = leaderBytes * bandwidthWeight / worker.LinkBytesPerSecond;
            return new StageTiming(maxLayers, transfer + (projection ? model.EmbeddingElements * projectionSeconds : 0),
                model.BlockElements * computeSecondsPerElement, vocabulary + (copies * model.EmbeddingElements +
                    (fetchEnd ? model.FinalElements : 0) + (fetchEmbedding ? model.PositionElements : 0)) * multiplier,
                model.BlockElements * multiplier, cache?.Start ?? 0, cache?.End ?? 0, computeSecondsPerElement,
                worker.MemoryBytes)
            {
                DiskCapacity = worker.CacheLimitBytes,
                // Even with parallel HTTP requests within a group, replacing the private
                // archive requires a serialized exchange for each group on every pass.
                RequestSeconds = !job.PhaseWeights ? 0 : worker.RoundTripSeconds * options.LatencyWeight *
                    (job.Training ? 2 : 1),
                // The first pass is already in Startup. Later groups are re-read in
                // order, including a reverse pass for training, inside the chain.
                ReloadRate = !job.PhaseWeights ? 0 : bandwidthWeight / worker.LinkBytesPerSecond *
                    ((job.Training ? 2 : 1) - 1.0 / frames)
            };
        }

        public double Execution(int count) => Fixed + count * Compute;
        public StageTiming WithWire(double transfer, double lookupSeconds) =>
            this with { Fixed = Fixed + transfer, LookupSeconds = lookupSeconds };

        public double LookupCost(TransformerShape model, LayerRange range) => LookupSeconds == 0 ? 0 :
            LookupSeconds * DecoderPayload.AddressesPerRow(model.Delta?.Streams?.Lexical, range);

        public double Execution(TransformerShape model, Workload job, LayerRange range)
        {
            double baseline = model.Storage == null && model.Hybrid == null ? Execution(range.Count) :
                Fixed + model.LayerElements(range) * SecondsPerElement;
            baseline += LookupCost(model, range);
            if (job.PhaseWeights)
            {
                var traffic = Reload(model, job, range, DiskCapacity);
                baseline += ReloadRate * traffic.Bytes + RequestSeconds * traffic.MinimumRequests;
            }
            return job.CheckpointActivations
                ? baseline + RecomputedElements(model, job, range, Capacity) * (SecondsPerElement / 3)
                : baseline;
        }
        public double Startup(int start, int count) =>
            FixedFetch + (count - Math.Max(0, Math.Min(start + count, WarmEnd) - Math.Max(start, WarmStart))) * Fetch;
        public double Cost(int start, int count, double inverseFrames) =>
            Execution(count) + Startup(start, count) * inverseFrames;

        public int Take(int start, int available, bool last, double limit, double inverseFrames)
        {
            int high = Math.Min(available, MaxLayers);
            if (high == 0 || last && high < available) return 0;
            if (Cost(start, high, inverseFrames) <= limit) return high;
            if (last || high == 1) return 0;
            if (Fetch == 0 || WarmEnd <= start || WarmStart >= start + high)
            {
                // Invert the linear part, checking the boundary in the original floating point order.
                double count = (limit - (Fixed + FixedFetch * inverseFrames)) / (Compute + Fetch * inverseFrames);
                int guess = Math.Clamp((int)count, 0, high - 1);
                if (Cost(start, guess + 1, inverseFrames) <= limit) return guess + 1;
                return guess > 0 && Cost(start, guess, inverseFrames) > limit ? guess - 1 : guess;
            }
            int low = 0;
            while (low + 1 < high)
            {
                int middle = (low + high) / 2;
                if (Cost(start, middle, inverseFrames) <= limit) low = middle;
                else high = middle;
            }
            return low;
        }
    }

    private static bool Fill(Span<int> counts, ReadOnlySpan<StageTiming> timings, int layers,
        double limit, double inverseFrames)
    {
        int cursor = 0;
        for (int i = 0; i < timings.Length; i++)
        {
            int available = layers - cursor - (timings.Length - i - 1);
            int count = timings[i].Take(cursor, available, i == timings.Length - 1, limit, inverseFrames);
            if (count == 0) return false;
            counts[i] = count;
            cursor += count;
        }
        return cursor == layers;
    }

    private static bool Balance(TransformerShape model, Workload job, ReadOnlySpan<WorkerOffer> workers,
        PlacementOptions options, long frames, RoleCapacities? capacities, ref PipelinePlacement? best, VariableWork? work = null)
    {
        int n = workers.Length;
        Span<StageTiming> timings = stackalloc StageTiming[n];
        Span<int> counts = stackalloc int[n];
        int total = 0;
        double minCompute = double.MaxValue, minSum = 0, minCold = 0, minBottleneck = 0;
        for (int i = 0; i < n; i++)
        {
            bool first = i == 0, last = i == n - 1;
            var worker = workers[i];
            int layers = n == 1 ? model.Layers : capacities!.Available(worker, first, last);
            if (layers == 0) return false;
            total += layers;
            double lookup = 0;
            double transfer = first ? 0 : options.WireSeconds(workers[0], worker, model, job, last, frames, out lookup);
            ref var time = ref timings[i];
            time = StageTiming.For(model, job, worker, layers, first, last, options, 0, frames).WithWire(transfer, lookup);
            minCompute = Math.Min(minCompute, time.Compute);
            minSum += time.Execution(1);
            minCold = Math.Max(minCold, time.FixedFetch);
            minBottleneck = Math.Max(minBottleneck, time.Execution(1));
        }
        if (total < model.Layers) return false;
        int parallel = Parallelism(job, options);
        // Even placing every remaining block on the fastest participant cannot improve this plan.
        // Return feasible so a slower prefix does not trigger another capacity search.
        minSum += (model.Layers - n) * minCompute;
        if (best != null && !VariableFetch(model, job) && minCold + minSum + (frames - 1) * Math.Max(minBottleneck, minSum / parallel)
            >= best.ProjectedSeconds) return true;
        double inverseFrames = 1.0 / frames;
        if (!Fill(counts, timings, model.Layers, double.MaxValue, inverseFrames)) return false;
        int cursor = 0;
        if (n > 1 && total > model.Layers)
        {
            double upper = 0, lower = 0;
            for (int i = 0; i < n; i++)
            {
                upper = Math.Max(upper, timings[i].Cost(cursor, counts[i], inverseFrames));
                lower = Math.Max(lower, timings[i].Execution(1) + timings[i].FixedFetch * inverseFrames);
                cursor += counts[i];
            }
            for (int iteration = 0; iteration < 26 && upper > lower; iteration++)
            {
                double midpoint = (lower + upper) * 0.5;
                if (Fill(counts, timings, model.Layers, midpoint, inverseFrames)) upper = midpoint;
                else lower = midpoint;
            }
            if (!Fill(counts, timings, model.Layers, upper, inverseFrames)) return false;
        }

        double estimate = Project(timings, counts, frames, parallel);
        if (n > 1 && total > model.Layers)
        {
            Span<int> proposal = stackalloc int[n];
            // Two-stage splits admit an exact search over all possible boundaries, including
            // mixed warm/cold shards and asymmetric processors with one dependent token stream.
            if (n == 2)
            {
                int end = Math.Min(timings[0].MaxLayers, model.Layers - 1);
                var pair = new PairTiming(model, job, options.BandwidthWeight, workers[0], workers[1],
                    timings[0], timings[1], VariableFetch(model, job));
                if (job.CheckpointActivations || job.PhaseWeights) estimate = double.MaxValue;
                for (int count = Math.Max(1, model.Layers - timings[1].MaxLayers); count <= end; count++)
                {
                    proposal[0] = count;
                    proposal[1] = model.Layers - count;
                    if (job.CheckpointActivations || job.PhaseWeights)
                    {
                        // The retained tensors can change at every feasible cut even
                        // when all layers are identical. Use the same scoring as Pairs.
                        double score = pair.At(count).Total(frames, parallel);
                        if (score >= estimate) continue;
                        estimate = score;
                        proposal.CopyTo(counts);
                        continue;
                    }
                    Improve(timings, counts, proposal, frames, parallel, ref estimate);
                }
            }
            else
            {
                // A completion can be dominated by a single chain of dependent tokens. Keep a
                // compute-optimal alternative in addition to the balanced throughput proposal.
                if (parallel == 1)
                {
                    AssignFastest(timings, proposal, model.Layers);
                    Improve(timings, counts, proposal, frames, parallel, ref estimate);
                }
                if (ReuseCached(timings, proposal, model.Layers))
                    Improve(timings, counts, proposal, frames, parallel, ref estimate);
            }
        }
        if (n == 1 || Variable(model) || job.CheckpointActivations || job.PhaseWeights)
        {
            if (n > 1 && !FitVariableRanges(model, job, workers, counts)) return false;
            if (work != null && n > 2 && n < model.Layers && total > model.Layers)
                new VariableBalance(model, job, workers, timings, options.BandwidthWeight, frames, parallel, work)
                    .Improve(counts, best?.ProjectedSeconds ?? double.MaxValue);
            // Ranking can use a uniform approximation, but compare actual byte ranges across candidates.
            cursor = 0;
            for (int i = 0; i < n; i++)
            {
                var range = new LayerRange(cursor, counts[i]);
                timings[i] = timings[i] with
                {
                    FixedFetch = FetchSeconds(model, job, workers[i], range, options.BandwidthWeight), Fetch = 0,
                    Fixed = timings[i].Execution(model, job, range), Compute = 0
                };
                cursor = range.End;
            }
            estimate = Project(timings, counts, frames, parallel);
        }
        if (best is not null && best.ProjectedSeconds <= estimate) return true;
        var stages = new StagePlacement[n];
        cursor = 0;
        for (int i = 0; i < n; i++)
        {
            var range = new LayerRange(cursor, counts[i]);
            stages[i] = new StagePlacement(workers[i].Id, range, Footprint(model, job, range),
                timings[i].Cost(cursor, counts[i], inverseFrames));
            cursor += counts[i];
        }
        best = new PipelinePlacement(stages, estimate);
        return true;
    }

    private static double Project(ReadOnlySpan<StageTiming> timings, ReadOnlySpan<int> counts, long frames, int parallel)
    {
        PathCost path = default;
        int cursor = 0;
        for (int i = 0; i < timings.Length; i++)
        {
            ref readonly var time = ref timings[i];
            path = path.Append(time.Startup(cursor, counts[i]), time.Execution(counts[i]));
            cursor += counts[i];
        }
        return path.Total(frames, parallel);
    }

    private static void Improve(ReadOnlySpan<StageTiming> timings, Span<int> current, ReadOnlySpan<int> proposal,
        long frames, int parallel, ref double estimate)
    {
        double time = Project(timings, proposal, frames, parallel);
        if (time >= estimate * (1.0 - 1e-10)) return;
        proposal.CopyTo(current);
        estimate = time;
    }

    private static void AssignFastest(ReadOnlySpan<StageTiming> timings, Span<int> counts, int layers)
    {
        Span<int> order = stackalloc int[timings.Length];
        Span<double> rates = stackalloc double[timings.Length];
        for (int i = 0; i < order.Length; i++) { order[i] = i; rates[i] = timings[i].Compute; }
        rates.Sort(order);
        counts.Fill(1);
        int remaining = layers - counts.Length;
        foreach (int i in order)
        {
            int extra = Math.Min(remaining, timings[i].MaxLayers - 1);
            counts[i] += extra;
            remaining -= extra;
            if (remaining == 0) break;
        }
    }

    private static bool ReuseCached(ReadOnlySpan<StageTiming> timings, Span<int> counts, int layers)
    {
        // A broad cache can overlap a narrower successor. Leave that successor
        // a usable layer inside its own interval, not just anywhere in the suffix.
        int end = layers;
        for (int i = timings.Length - 1; i >= 0; i--)
        {
            ref readonly var time = ref timings[i];
            if (time.Fetch > 0) end = Math.Min(end, time.WarmEnd);
            if (end <= i || time.Fetch > 0 && end <= time.WarmStart) return false;
            counts[i] = end--;
        }
        int start = 0;
        for (int i = 0; i < timings.Length; i++)
        {
            ref readonly var time = ref timings[i];
            if (time.Fetch > 0 && (start < time.WarmStart || start >= time.WarmEnd)) return false;
            counts[i] = Math.Min(time.MaxLayers, counts[i] - start);
            if (counts[i] <= 0) return false;
            start += counts[i];
        }
        return start == layers;
    }
}
