namespace InfiniteGPU.Compute.Planning;

public sealed record PlacementAttempt(Workload Workload, PipelinePlacement? Placement);

public static partial class PipelinePlanner
{
    /// <summary>Finds a placement without truncating context, changing a training batch or overriding
    /// an explicit precision. Optional matrix buffers are the first allocation to give up.</summary>
    public static PlacementAttempt Fit(TransformerShape model, Workload initial, IReadOnlyList<WorkerOffer> offers,
        int requested, PlacementOptions options, bool allowNativeBfloat16, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        initial.ValidateMode();
        initial.ResidentProjections?.Validate(model, initial.StreamWeights);
        bool automatic = !initial.StreamWeights || initial.ResidentProjections != null;
        if (initial.ResidentProjections != null) initial = initial with { ResidentProjections = null };
        if (offers.Count == 0 || requested > offers.Count) return new(initial, null);
        options = options.Snapshot();
        var result = FitCore(model, initial, offers, requested, options, allowNativeBfloat16, ct);
        if (automatic && result.Placement != null) result = RetainProjections(model, result, offers, options);
        if (options.AllowTensorSlices && requested != 1 && options.MaximumStages > 1 &&
            (result.Placement == null || result.Workload.StreamWeights || result.Workload.AttentionPageTokens > 0) &&
            Cluster.TensorTraining.Supports(model, initial) && !initial.PhaseWeights && TensorSlice.Supports(model) &&
            offers.Count(o => o.SupportsTensorWork(initial)) >= Math.Max(2, requested))
        {
            var split = FitTensors(model, initial, offers, requested, options, allowNativeBfloat16, ct);
            if (split != null)
            {
                if (automatic) split = RetainProjections(model, split, offers, options);
                if (result.Placement == null || PreferTensorPlan(model, result, split, offers, options)) return split;
            }
        }
        if (result.Placement != null) return result;

        // Only a host with a pinned, random-access source can reload projections. First
        // exhaust ordinary placements across the entire cohort, including paged history.
        if (!options.AllowWeightPhases || initial.PhaseWeights) return result;
        long leastDisk = offers.Min(o => o.CacheLimitBytes);
        if (leastDisk == long.MaxValue) return result;
        var all = new LayerRange(0, model.Layers);
        long storage = checked(StoredBytes(model, initial, all) + ScratchBytes(model, initial, all));
        // Paging may introduce disk pressure even when a whole archive would fit.
        if (leastDisk >= storage && (initial.TrainingOnly || initial.AttentionPageTokens != 0 ||
            leastDisk - storage >= AttentionLayout.For(model, all).FileBytes(model, initial))) return result;
        var phased = initial with { StreamWeights = true, PhaseWeights = true, MatrixWorkspaceBytes = 0 };
        var fallback = FitCore(model, phased, offers, requested, options, allowNativeBfloat16, ct);
        if (fallback.Placement != null) return fallback;
        if (!options.AllowWeightRows) return result;
        var sliced = FitCore(model, phased with { SliceWeightRows = true }, offers, requested, options, allowNativeBfloat16, ct);
        return sliced.Placement == null ? result : sliced;
    }

    private static PlacementAttempt FitCore(TransformerShape model, Workload initial, IReadOnlyList<WorkerOffer> offers,
        int requested, PlacementOptions options, bool allowNativeBfloat16, CancellationToken ct)
    {
        // A previous assignment may have retained a different suffix on each PC.
        // Fit a new cohort from the same label geometry and its current capacities.
        if (initial.CheckpointPattern != null) initial = initial with { CheckpointPattern = null };
        if (Try(initial) is { } direct) return direct;

        var work = initial with { MatrixWorkspaceBytes = 0 };
        if (FullChunk(work, initial.MatrixWorkspaceBytes == 0) is { } full) return full;
        if (allowNativeBfloat16 && work.WeightBytes == 4 && work.SourceWeightBytes == 2)
        {
            work = work with { WeightBytes = 2 };
            if (FullChunk(work, false) is { } native) return native;
        }

        // A training chunk determines which labels are supervised together. Neither the batch
        // nor the segmentation may change. Inference can instead tile a long prefill.
        var minimum = work with { ConcurrentSequences = 1 };
        if (!work.Training && SmallerChunk(minimum) is { } resident) return resident;
        if (!work.StreamWeights)
        {
            // Read only frozen projections in tiles as a last resort. Restore the original
            // concurrency when switching modes, even when the resident model fit no sequences.
            var streamed = work with { StreamWeights = true };
            if (FullChunk(streamed, false) is { } fit) return fit;
            if (!work.Training && SmallerChunk(minimum with { StreamWeights = true }) is { } tiled) return tiled;
        }
        // Keep every label and packed segment intact. Recompute groups only after
        // resident and streamed weights both failed with the original training chunk.
        var replay = work.Training && !work.CheckpointActivations && model.Layers > 1
            ? work with { CheckpointActivations = true } : null;
        if (replay != null)
        {
            if (FullChunk(replay, false) is { } retained) return retained;
            if (!replay.StreamWeights && FullChunk(replay with { StreamWeights = true }, false) is { } tiled)
                return tiled;
        }
        // Only after every in-memory history has failed, allow exact blockwise attention
        // backed by local disk. Each offer must also fit its assigned history on disk.
        if (!work.TrainingOnly && work.AttentionPageTokens == 0 &&
            AttentionLayout.For(model, new(0, model.Layers)).Count > 0 &&
            model.KeyValueWidth > 0 && model.KeyValueWidth <= Array.MaxLength / (2 * sizeof(float)))
        {
            if (WithDiskHistory(work) is { } history) return history;
            if (replay != null && WithDiskHistory(replay) is { } replayed) return replayed;
        }
        return new(minimum, null);

        PlacementAttempt? WithDiskHistory(Workload candidate) =>
            Paged(candidate) ?? (candidate.StreamWeights ? null : Paged(candidate with { StreamWeights = true }));

        PlacementAttempt? Paged(Workload candidate)
        {
            // Aim for one conversion tile of KV and one mask tile of scores. These are
            // throughput targets only. A constrained host can go down to a single key.
            int Preferred(int chunk) => Math.Max(1, (int)Math.Min(candidate.ContextTokens,
                Math.Min(ConversionBufferBytes / (2L * sizeof(float) * model.KeyValueWidth),
                    MaximumPrefixMaskBytes / ((model.Heads + 2L) * sizeof(float) * chunk))));
            var preferred = candidate with { AttentionPageTokens = Preferred(candidate.ChunkTokens) };
            if (FullChunk(preferred, false) is { } directPage) return directPage;
            var smallest = candidate with { AttentionPageTokens = 1 };
            var fit = preferred.AttentionPageTokens == 1 ? null : FullChunk(smallest, false);
            // Shrinking a training chunk would change the supervised sequence boundaries.
            if (!candidate.Training) fit ??= SmallerChunk(smallest with { ConcurrentSequences = 1 });
            if (fit == null) return null;
            int high = Preferred(fit.Workload.ChunkTokens);
            if (high == 1) return fit;
            return Largest(high, size => fit.Workload with { AttentionPageTokens = size, CheckpointPattern = null }, fit);
        }

        PlacementAttempt? Try(Workload candidate)
        {
            ct.ThrowIfCancellationRequested();
            var search = candidate.CheckpointActivations ? candidate with { AdaptCheckpointGroups = true } : candidate;
            var plan = FindPlan(model, search, offers, requested, options, ct);
            if (plan == null) return null;
            return candidate.CheckpointActivations
                ? AssignGroups(model, candidate, offers, plan) : new(candidate, plan);
        }

        PlacementAttempt? FullChunk(Workload candidate, bool tried)
        {
            if (!tried && Try(candidate) is { } fullSize) return fullSize;
            if (candidate.ConcurrentSequences <= 1) return null;
            return Largest(candidate.ConcurrentSequences - 1, size => candidate with { ConcurrentSequences = size });
        }

        PlacementAttempt? SmallerChunk(Workload candidate)
        {
            var fit = Largest(candidate.ChunkTokens - 1, size => candidate with { ChunkTokens = size });
            if (fit == null || initial.ConcurrentSequences == 1) return fit;
            return Largest(initial.ConcurrentSequences, size => fit.Workload with { ConcurrentSequences = size }, fit);
        }

        // Memory and disk are monotone at fixed precision and storage mode.
        PlacementAttempt? Largest(int high, Func<int, Workload> candidate, PlacementAttempt? known = null)
        {
            if (high < 1) return null;
            var best = known ?? Try(candidate(1));
            if (best == null) return null;
            int low = 2;
            while (low <= high)
            {
                int size = low + (high - low) / 2;
                if (Try(candidate(size)) is { } larger)
                {
                    best = larger;
                    low = size + 1;
                }
                else high = size - 1;
            }
            return best;
        }
    }

    /// <summary>Retain layer vectors, input normalization and the per-projection row buffers.
    /// Input/output matrices stay on disk. Account for the conversion tile and the device copy.</summary>
    private static long StreamedBytes(TransformerShape model, LayerRange layers, int width)
    {
        checked
        {
            long channels = model.Width;
            bool follower = layers.Slice is { Index: > 0 };
            long vectors = model.Absolute == null
                ? (model.Residuals == null ? 2 : 4) * channels + (model.QueryKeyNorm ? 2L * model.HeadWidth : 0L)
                    + (model.AttentionBias ? model.QueryWidth + 2L * model.KeyValueWidth : 0L)
                    + (model.OutputBias ? channels : 0L) +
                    (model.FeedForwardBias ? 2L * model.Expansion + (follower ? 0 : channels) : 0L)
                    + (model.Gated != null ? 2 * channels : 0L)
                : (follower ? 4 : 6) * channels + 3L * model.QueryWidth + model.Expansion;
            if (layers.Slice is { Heads: 0 })
                vectors = model.Absolute == null
                    ? (model.Residuals == null ? 1 : 2) * channels + (model.FeedForwardBias ? 2L * model.Expansion : 0)
                    : 2 * channels + model.Expansion;
            else if (model.Latent is { } latent && layers.Slice != null)
                vectors = 2 * channels + latent.TensorElements(model, true) +
                    (model.FeedForwardBias ? 2L * model.Expansion + (follower ? 0 : channels) : 0);
            long retained = vectors * layers.Count + (!follower && layers.Start == 0 ? model.ResidentPositions(true) : 0) +
                (!follower && layers.End == model.Layers ? model.FinalElements : 0);
            if (model.CrossAttention is { } cross && layers.Slice != null)
                retained = cross.TensorElements(model, !follower, true) +
                    (follower ? 0 : model.ResidentPositions(true) + model.FinalElements);
            long widest = Math.Max(Math.Max(channels, model.Expansion), model.QueryWidth);
            if (model.StateSpace is { } state && layers.Slice != null)
            {
                long vectorsPerChannel = state.States + (long)state.Kernel + 2 +
                    (state.Bias ? 2 : 0) + (state.ConvolutionBias ? 1 : 0);
                retained = ((state.Bias && !follower ? 2 : 1) * channels +
                    vectorsPerChannel * model.Expansion) * layers.Count + (follower ? 0 : model.FinalElements);
                widest = Math.Max(widest, Math.Max(state.Rank, state.Projected));
            }
            if (model.Latent is { } mla && layers.Slice is { Heads: > 0 })
                widest = Math.Max(widest, Math.Max(mla.QueryRank, Math.Max(mla.KeyValueRank, (long)model.Heads * mla.Value)));
            if (model.Delta is { } delta && layers.Slice is { Heads: > 0 })
            {
                retained += delta.TensorElements(model, true) - 2L * model.HeadWidth * layers.Count;
                widest = Math.Max(widest, Math.Max(delta.ValueWidth, model.ProjectedQueryWidth));
            }
            if (layers.Slice is { Index: 0 } && TensorSelection.For(model) is { } selection)
                retained += selection.Elements(model, true);
            if (layers.Slice is { Index: 0 } && model.Latent?.Loop is { } loop)
                retained += (channels + 1) * loop.Cycles;
            if (layers.Slice is { } rank && model.Delta?.Streams is { } streams)
            {
                retained -= (rank.Heads == 0 ? 1 : 2) * channels * layers.Count;
                if (!follower)
                {
                    retained += streams.TensorElements(model, true);
                    widest = Math.Max(widest, Math.Max(model.StateWidth, streams.Lexical?.Width ?? 0));
                }
            }
            if (model.Experts is { } experts)
            {
                if (!follower && experts.CorrectionBias)
                    retained += (long)experts.Pattern.AsSpan().Count('e') * experts.Count;
                widest = Math.Max(widest, Math.Max(experts.Channels, experts.SharedChannels));
            }
            if (model.Absolute != null) widest = Math.Max(widest, 3L * model.QueryWidth);
            long tile = Math.Max(ConversionBufferBytes, widest * sizeof(float));
            return retained * width + 3 * tile;
        }
    }
}
