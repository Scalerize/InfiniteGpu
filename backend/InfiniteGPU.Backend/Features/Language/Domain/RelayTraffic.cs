using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;

namespace InfiniteGPU.Backend.Features.Language.Domain;

/// <summary>The leader contacts each other stage. Hidden states travel in both directions
/// except for the final untied head, which returns a token or a loss gradient.</summary>
internal readonly record struct RelayTraffic(long IntermediateBytes, long FinalBytes)
{
    internal const int SocketHeader = 12;
    internal static readonly int RequestBytes = DecoderCodec.Encode(new DecoderRequest(DecoderOp.Release, Guid.Empty)).Length;
    internal static readonly int ReplyBytes = DecoderCodec.Encode(new DecoderReply()).Length;
    private long[]? Lookups { get; init; }

    // Routing hint only. The tokenizer runs on the leader and decoding can stop early.
    internal static RelayTraffic Estimate(TransformerShape shape, Workload job, PlacementOptions routing,
        ReadOnlySpan<LayerRange> layers = default)
    {
        if (job.Training)
        {
            long inputs = Math.Min(int.MaxValue, (long)routing.EstimatedInputTokens * job.Frames);
            long frames = Math.Max(job.Frames, Chunks(inputs, job.ChunkTokens));
            if (layers is [{ Slice: not null }, ..])
                return TensorUpdates(job, shape, layers, inputs, frames, frames, estimate: true);
            return Training(job, shape, inputs, frames, frames).WithLookups(shape, inputs, layers);
        }

        long prompts = Math.Min(job.ContextTokens, routing.EstimatedInputTokens);
        long tokens = Math.Min(job.Frames, job.ContextTokens - prompts + 1);
        var replay = ContextReplay.For(shape, job, prompts, tokens);
        long positions = (prompts + tokens - 1 + replay.Positions) * routing.InferenceSequences;
        long calls = (Chunks(prompts, job.ChunkTokens) + tokens + replay.Calls) * routing.InferenceSequences;
        int releases = (replay.Calls == 0 ? 1 : 2) * routing.InferenceSequences;
        long? selections = layers is [{ Slice: not null }, ..] ? checked(
            TensorSelection.For(shape)?.GenerationBytes(shape, job, prompts, tokens) * routing.InferenceSequences) : null;
        return Inference(job, shape, positions, calls, tokens * routing.InferenceSequences, routing.InferenceSequences)
            .WithLookups(shape, positions, layers, job, calls - releases, releases, tokens * routing.InferenceSequences,
                selections: selections, estimate: true);
    }

    // Only mandatory bytes may prevent a relay from starting. Assume EOS on the first token,
    // optimally packed frames and lossless 2-byte values wherever BF16 is possible.
    internal static RelayTraffic Minimum(ClusterJob job, WorkerReady leader)
    {
        long positions = leader.InputPositions;
        if (positions == 0) return default; // Earlier peers did not report token counts.
        var shape = job.Model.Config.Shape;
        var work = job.Workload;
        long frames = Chunks(positions, work.ChunkTokens);
        if (job.Epochs > 0)
        {
            int steps = leader.TotalSteps;
            if (positions < steps || positions > int.MaxValue || frames > (long)steps * job.SequencesPerStep)
                throw new InvalidDataException("Invalid training position count.");
            if (job.TensorParallel)
                return TensorUpdates(work, shape, job.Layers, positions, Math.Max(frames, steps), steps, estimate: false);
            return Training(work, shape, positions, Math.Max(frames, steps), steps)
                .WithLookups(shape, positions, job.Layers);
        }
        int count = job.DecoderSequences;
        if (positions < count || positions > (long)count * work.ContextTokens)
            throw new InvalidDataException("Invalid prompt position count.");
        if (job.Model.Config.CrossAttention is { } source)
            frames = checked(count * Chunks(source.PrefixTokens, work.ChunkTokens));
        return Inference(work, shape, positions, Math.Max(frames, count) + count, count, count,
            job.ExplicitLanguageWindows).WithLookups(shape, positions, job.Layers, work, Math.Max(frames, count), count,
                source: job.Source());
    }

    private RelayTraffic WithLookups(TransformerShape model, long positions, ReadOnlySpan<LayerRange> layers,
        Workload? work = null, long chunks = 0, int sequences = 0, long generated = 0, SourceTransfer? source = null,
        long? selections = null, bool estimate = false)
    {
        if (layers is [{ Slice: not null }, ..] && work != null)
        {
            // Hidden rows cross the link in both directions. The encoded source is transmitted
            // once, only to the attention ranks. A BF16 partial sum may still require FP32.
            var memory = source ?? SourceTransfer.For(model.CrossAttention, work.ChunkTokens, sequences);
            chunks = checked(chunks + memory.ExtraCalls);
            long projections = layers[0].Slice!.TokenCount == 0 ? 0 : Math.Max(generated, sequences);
            if (model.StateSpace is { } state)
            {
                // Parameter reduction and selective scan exchange rows of different widths.
                long total = checked(Headers(2L * model.Layers * chunks + sequences + projections) +
                    positions * model.Layers * 2 * (model.Width + (long)state.Projected) * work.WeightBytes +
                    projections * model.Width * work.WeightBytes);
                return new(total, total);
            }
            int visits = TensorCalls.ExecutedLayers(model);
            long feed = checked(Headers(visits * chunks + sequences + projections) +
                positions * (visits * 2L * model.Width * work.WeightBytes + TensorSlice.RouteBytes(model)) +
                projections * model.Width * work.WeightBytes);
            long attention = checked(Headers(visits * chunks) - SocketHeader +
                positions * visits * (2L * model.Width * work.WeightBytes + work.PositionBytes(model)));
            attention = checked(attention + (selections ?? TensorSelection.For(model)?.Bytes(positions, sequences) ?? 0));
            if (model.CrossAttention != null)
                attention = checked(2 * attention + Headers(memory.Calls) - SocketHeader +
                    memory.Positions * model.Width * work.WeightBytes);
            // A wide contribution can still be packed losslessly. Reserve the
            // expected FP32 cost for routing without raising the mandatory floor.
            if (estimate) attention = checked(attention + positions * TensorCalls.AttentionExtraBytes(model, work));
            if (layers[^1].Slice is not { Heads: 0 }) return new(checked(feed + attention), checked(feed + attention));
            var extra = new long[layers.Length - 1];
            for (int i = 0; i < extra.Length; i++)
                if (layers[i + 1].Slice is { Heads: > 0 }) extra[i] = attention;
            return new(feed, feed) { Lookups = extra };
        }
        var lexical = model.Delta?.Streams?.Lexical;
        if (layers.Length < 2 || lexical == null && model.Latent == null) return this;
        var bytes = new long[layers.Length - 1];
        for (int i = 0; i < bytes.Length; ++i)
        {
            bytes[i] = checked(positions * DecoderPayload.AddressesPerRow(lexical, layers[i + 1]) * sizeof(int));
            if (model.Latent is not { } latent || work == null) continue;
            var range = layers[i + 1];
            long repeats = (latent.Loop?.Visits(range) ?? 1) - 1L;
            long extra = checked(repeats * (Headers(chunks) - SocketHeader + 2L * model.Width * positions * work.WeightBytes));
            if (latent.Index is { } index)
            {
                long ranked = Math.Max(0, positions - (long)sequences * index.Budget);
                long selected = checked(ranked * index.Budget * sizeof(int));
                if (latent.Shared(range.Start)) extra = checked(extra + selected);
                if (range.End < model.Layers && latent.Shared(range.End)) extra = checked(extra + selected);
            }
            bytes[i] = extra;
        }
        return this with { Lookups = bytes };
    }

    internal int MaximumStages(long budget, int maximum)
    {
        if (Lookups != null) budget -= Lookups.Sum();
        if (maximum < 2 || FinalBytes > budget) return 1;
        return 2 + (int)Math.Min(maximum - 2, (budget - FinalBytes) / IntermediateBytes);
    }

    internal bool Fits(ReadOnlySpan<bool> direct, long budget)
    {
        if (Lookups != null && Lookups.Length != direct.Length)
            throw new InvalidDataException("Missing routing information for decoder stages.");
        for (int i = 0; i < direct.Length; ++i)
        {
            if (direct[i]) continue;
            budget -= checked((i == direct.Length - 1 ? FinalBytes : IntermediateBytes) + (Lookups?[i] ?? 0));
            if (budget < 0) return false;
        }
        return true;
    }

    private static RelayTraffic Inference(Workload job, TransformerShape shape, long positions, long calls, long tokens,
        int sequences, int explicitLanguage = 0)
    {
        var source = SourceTransfer.For(shape.CrossAttention, job.ChunkTokens, sequences, explicitLanguage);
        long bytes = (long)shape.Width * job.WeightBytes;
        long states = (long)shape.StateWidth * job.WeightBytes;
        long requests = checked(Headers(calls + source.Calls + source.ExtraCalls) + (states + job.PositionBytes(shape)) * positions +
            source.Positions * bytes);
        return new(checked(requests + states * positions),
            checked(requests + (job.ReturnToEmbedding ? bytes * (tokens + source.ExtraProjections) : 0)));
    }

    // Every non-empty training run must commit at least one frame and one gradient
    // barrier. This is safe to check before admitting any model or dataset transfer.
    internal static RelayTraffic FirstTensorUpdate(Workload job, TransformerShape shape, ReadOnlySpan<LayerRange> layers) =>
        TensorUpdates(job, shape, layers, positions: 1, frames: 1, steps: 1, estimate: false);

    private static RelayTraffic TensorUpdates(Workload job, TransformerShape shape, ReadOnlySpan<LayerRange> layers,
        long positions, long frames, long steps, bool estimate)
    {
        if (layers.Length < 2) throw new InvalidDataException("A tensor update requires multiple ranks.");
        long minimum = long.MaxValue;
        var costs = new long[layers.Length - 1];
        for (int i = 0; i < costs.Length; i++)
        {
            var slice = layers[i + 1].Slice!;
            long calls = TensorTraining.Calls(shape, job, slice, frames, steps);
            costs[i] = checked(Headers(calls) + TensorTraining.LinkBytes(shape, job, slice, positions, steps, estimate));
            minimum = Math.Min(minimum, costs[i]);
        }
        for (int i = 0; i < costs.Length; i++) costs[i] -= minimum;
        return new(minimum, minimum) { Lookups = costs };
    }

    private static RelayTraffic Training(Workload job, TransformerShape shape, long positions, long frames, long steps)
    {
        long roundTrip = checked(2L * shape.StateWidth * positions * job.WeightBytes);
        long requests = checked(Headers(2 * (frames + steps)) + roundTrip);
        long final = checked(positions * (job.ReturnToEmbedding ? 2L * shape.Width * job.WeightBytes : sizeof(int)));
        return new(checked(requests + roundTrip), checked(requests + final));
    }

    private static long Headers(long calls) =>
        checked(calls * (RequestBytes + ReplyBytes + 2 * SocketHeader) + SocketHeader);

    private static long Chunks(long positions, int chunk) => 1 + (positions - 1) / chunk;
}
