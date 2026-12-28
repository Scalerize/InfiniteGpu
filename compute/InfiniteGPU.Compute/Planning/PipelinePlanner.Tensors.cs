namespace InfiniteGPU.Compute.Planning;

public static partial class PipelinePlanner
{
    // Keep an ordinary in-memory pipeline when one exists. A collective has two barriers per
    // layer and is useful when the alternative is repeated disk I/O or no placement at all.
    private static PlacementAttempt? FitTensors(TransformerShape model, Workload initial,
        IReadOnlyList<WorkerOffer> offers, int requested, PlacementOptions options, bool allowBfloat16,
        CancellationToken ct, bool exact = false)
    {
        // Even a feed-forward-only rank needs one aligned channel, the shared
        // weights and the source conversion buffer. Discard unusable offers
        // before any search so their RAM or disk cannot mask a shortage.
        var storage = TensorStorage.Measure(model, initial.SourceWeightBytes ?? initial.WeightBytes);
        long minimumDisk = checked(storage.Shared - storage.AttentionShared + storage.Neuron);
        long tile = Math.Min(ConversionBufferBytes, (long)model.Width * storage.Alignment.Neurons *
            (initial.SourceWeightBytes ?? sizeof(float)));
        var candidates = offers.Where(o => o.SupportsTensorWork(initial) && o.CacheLimitBytes > 0 &&
            o.CacheLimitBytes >= minimumDisk && o.MemoryBytes - initial.RuntimeBytes >= tile).ToArray();
        int limit = Math.Min(TensorSlice.MaximumRanks(model), Math.Min(candidates.Length, options.MaximumStages));
        if (limit < Math.Max(requested, 2)) return null;
        if (exact) return Try(initial);
        var work = initial with { MatrixWorkspaceBytes = 0,
            ConcurrentSequences = initial.Training ? 1 : initial.ConcurrentSequences };
        if (TryChunks(work) is { } resident) return resident;
        if (allowBfloat16 && work is { WeightBytes: 4, SourceWeightBytes: 2 })
        {
            work = work with { WeightBytes = 2 };
            if (TryChunks(work) is { } native) return native;
        }
        var streamed = work with { StreamWeights = true };
        if (!work.StreamWeights && TryChunks(streamed) is { } tiled) return tiled;
        if (work.TrainingOnly && !work.CheckpointActivations && model.Layers > 1)
        {
            var replay = work with { CheckpointActivations = true };
            if (Try(replay) is { } residentReplay) return residentReplay;
            if (!work.StreamWeights && Try(replay with { StreamWeights = true }) is { } streamedReplay)
                return streamedReplay;
        }
        if (work.TrainingOnly || work.AttentionPageTokens != 0 || model.KeyValueWidth == 0 ||
            model.KeyValueWidth > Array.MaxLength / (2 * sizeof(float)) ||
            AttentionLayout.For(model, new(0, model.Layers)).Count == 0) return null;
        if (!work.StreamWeights && Paged(work) is { } residentPaged) return residentPaged;
        return Paged(streamed);

        PlacementAttempt? Paged(Workload candidate)
        {
            int Preferred(int chunk) => Math.Max(1, (int)Math.Min(candidate.ContextTokens,
                Math.Min(ConversionBufferBytes / (2L * sizeof(float) * model.KeyValueWidth),
                    MaximumPrefixMaskBytes / ((model.Heads + 2L) * sizeof(float) * chunk))));
            int page = Preferred(candidate.ChunkTokens);
            if (page > 1 && Try(candidate with { AttentionPageTokens = page }) is { } direct) return direct;
            if (TryChunks(candidate with { AttentionPageTokens = 1 }) is not { } fit) return null;
            int low = 2, high = Preferred(fit.Workload.ChunkTokens);
            while (low <= high)
            {
                int size = low + (high - low) / 2;
                if (Try(fit.Workload with { AttentionPageTokens = size }) is { } larger)
                {
                    fit = larger;
                    low = size + 1;
                }
                else high = size - 1;
            }
            return fit;
        }

        PlacementAttempt? TryChunks(Workload input)
        {
            if (Try(input) is { } direct) return direct;
            if (input.Training || input.ConcurrentSequences == 1 && input.ChunkTokens == 1) return null;
            var minimum = input with { ConcurrentSequences = 1, ChunkTokens = 1 };
            if (Try(minimum) is not { } fit) return null;
            int low = 2, high = input.ChunkTokens;
            while (low <= high)
            {
                int chunk = low + (high - low) / 2;
                if (Try(minimum with { ChunkTokens = chunk }) is { } better)
                {
                    fit = better;
                    low = chunk + 1;
                }
                else high = chunk - 1;
            }
            low = 2;
            high = input.ConcurrentSequences;
            while (low <= high)
            {
                int count = low + (high - low) / 2;
                if (Try(fit.Workload with { ConcurrentSequences = count }) is { } more)
                {
                    fit = more;
                    low = count + 1;
                }
                else high = count - 1;
            }
            return fit;
        }

        PlacementAttempt? Try(Workload candidate)
        {
            ct.ThrowIfCancellationRequested();
            var solver = new TensorPlacement(model, candidate, options, false, ct, storage);
            var measured = ProjectionRates(model, candidate, options, candidates) ?? candidates;
            var best = solver.Find(measured, requested, limit);
            int rows = model.Vocabulary / TensorAlignment.For(model)!.Value.Tokens;
            int ranks = !candidate.Training && TensorSlice.CanDivideVocabulary(model) ? Math.Min(limit, rows) : 0;
            if (ranks >= Math.Max(2, requested) && (best == null || !candidate.StreamWeights &&
                model.EmbeddingElements * 8d >= (double)model.Layers * model.BlockElements))
            {
                var distributed = new TensorPlacement(model, candidate, options, true, ct, storage)
                    .Find(measured, requested, ranks);
                if (distributed != null && (best == null || distributed.ProjectedSeconds < best.ProjectedSeconds))
                    best = distributed;
            }
            return best != null ? new(candidate, best) : null;
        }
    }

    // Both models already charge for the actual matrix read. A streamed projection additionally
    // fills a row buffer on every pass. Use the measured memory rate as a conservative lower bound
    // on that cost. Do not trade a warm local execution for a slower remote collective.
    public static bool PreferTensorPlan(TransformerShape model, PlacementAttempt regular, PlacementAttempt split,
        IReadOnlyList<WorkerOffer> offers, PlacementOptions options)
    {
        var rates = offers.ToDictionary(o => o.Id, o => o.ComputeBytesPerSecond, StringComparer.Ordinal);
        return Estimate(split) < Estimate(regular);

        double Estimate(PlacementAttempt plan)
        {
            double total = plan.Placement!.ProjectedSeconds;
            var job = plan.Workload;
            if (!job.StreamWeights || model.Gated != null || !TensorSlice.CanRetain(model)) return total;
            double visits = options.Frames(job, model) * (job.Training ? 2d : 1), extra = 0;
            foreach (var stage in plan.Placement.Stages)
            {
                var range = stage.Layers;
                var local = range.Slice?.Local(model) ?? model;
                bool projects = range.Slice is { TokenCount: > 0 } || range.Slice is not { Index: > 0 } &&
                    (job.ReturnToEmbedding ? range.Start == 0 : range.End == model.Layers);
                var retained = range.SliceRetention ?? job.ResidentProjections;
                double body = ProjectionRetention.LayerBytes(local, range.Start, job.WeightBytes) * (double)range.Count;
                body -= retained?.Bytes(local, range, false, job.WeightBytes) ?? 0;
                int rows = range.Slice is { TokenCount: > 0 } partial ? partial.TokenCount : model.Vocabulary;
                double head = projects && retained?.Head != true
                    ? (double)rows * model.Width * job.WeightBytes *
                        (job.Training ? visits : (double)job.Frames * options.InferenceSequences) : 0;
                double seconds = (Math.Max(0, body) * visits + head) / rates[stage.Worker];
                extra = range.Slice == null ? extra + seconds : Math.Max(extra, seconds);
            }
            return total + extra;
        }
    }

    private static IEnumerable<LayerRange> EqualSlices(TransformerShape model, int count)
    {
        var alignment = TensorAlignment.For(model)!.Value;
        int active = Math.Min(count, TensorSlice.AttentionRanks(model, alignment));
        var grid = HeadGrid.For(model, active, alignment);
        int groups = model.Expansion / alignment.Neurons;
        for (int b = 0; b < grid.Bands; ++b)
        {
            int begin = b * active / grid.Bands, end = (b + 1) * active / grid.Bands;
            for (int i = begin; i < end; i++)
            {
                int first = (int)((long)(i - begin) * grid.Units / (end - begin));
                int next = (int)((i + 1L - begin) * grid.Units / (end - begin));
                int neuron = (int)((long)i * groups / count) * alignment.Neurons;
                int finish = (int)((i + 1L) * groups / count) * alignment.Neurons;
                yield return new(0, model.Layers) { Slice = grid.Slice(i, count, b, first, next - first) with
                    { FirstNeuron = neuron, Neurons = finish - neuron } };
            }
        }
        for (int i = active; i < count; ++i)
        {
            int neuron = (int)((long)i * groups / count) * alignment.Neurons;
            int finish = (int)((i + 1L) * groups / count) * alignment.Neurons;
            yield return new(0, model.Layers)
                { Slice = new(i, count, model.Heads, 0, model.KeyValueHeads, 0, neuron, finish - neuron) };
        }
    }

    // Prefer whole KV groups. If there are fewer keys than ranks, split query heads within
    // each key separately. Only that key and its value have to be repeated on the peers.
    private readonly record struct HeadGrid(int Bands, int Units, int QueryStep, int KeyStep, int NeuronStep)
    {
        public static HeadGrid For(TransformerShape model, int count, TensorAlignment alignment)
        {
            if (count == 0) return new(0, 0, 0, 0, alignment.Neurons);
            int group = model.Heads / model.KeyValueHeads;
            int keys = alignment.KeyStep(group);
            return count <= model.KeyValueHeads / keys
                ? new(1, model.KeyValueHeads / keys, keys * group, keys, alignment.Neurons)
                : new(model.KeyValueHeads, group / alignment.Heads, alignment.Heads, 0, alignment.Neurons);
        }

        public TensorSlice Slice(int i, int n, int band, int first, int units) => Bands == 0
            ? new(i, n, 0, 0, 0, 0, 0, NeuronStep)
            : new(i, n, (band * Units + first) * QueryStep, units * QueryStep,
                KeyStep == 0 ? band : first * KeyStep, KeyStep == 0 ? 1 : units * KeyStep, 0, NeuronStep);
    }
}
