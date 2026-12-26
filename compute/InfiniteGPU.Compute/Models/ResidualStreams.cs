using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Parallel residual streams mixed before each block. Only the combined vector
/// enters attention or the feed-forward projection.</summary>
public sealed record ResidualStreams(int Count, int Rank, PerLayerEmbedding? Lexical)
{
    internal static ResidualStreams? Read(JsonElement text, string root, Dictionary<string, WeightSlice> map)
    {
        if (!text.TryGetProperty("hc_count", out var count) || count.ValueKind == JsonValueKind.Null)
        {
            if (map.ContainsKey(root + "hyper_connection_mixer.hc_norm.weight") ||
                text.TryGetProperty("ple_layer_ids", out var layers) && layers.ValueKind == JsonValueKind.Array && layers.GetArrayLength() > 0)
                throw new InvalidDataException(TensorProgram.Incomplete);
            return null;
        }
        if (!map.ContainsKey(root + "hyper_connection_mixer.hc_norm.weight") ||
            !text.TryGetProperty("hc_lowrank", out var rank)) throw new InvalidDataException(TensorProgram.Incomplete);
        return new(count.GetInt32(), rank.GetInt32(), PerLayerEmbedding.Read(text, root, map));
    }

    internal void Validate(TransformerShape model)
    {
        if (Count < 1 || Rank < 1 || model.Width < 1 || model.Delta is not { RawParameters: true, ChannelsLast: false } ||
            model.Residuals != null || model.StateSpace != null || model.CrossAttention != null || model.Hybrid != null)
            throw new InvalidDataException(TensorProgram.Incomplete);
        _ = checked(model.Width * Count);
        Lexical?.Validate(model.Layers, model.Vocabulary);
    }

    // Each mixer holds normalized streams, projected gates and a scaled update.
    // The lookup additionally needs the per-head row buffer and a depthwise
    // convolution. The backing row table itself is read directly from disk.
    internal long Workspace(TransformerShape model, int tokens, LayerRange layers)
    {
        checked
        {
            long mixed = 6L * model.StateWidth + 2L * Rank + Count;
            if (Lexical is { } rows && rows.CountIn(layers) > 0)
                mixed = Math.Max(mixed, 8L * model.StateWidth + 2L * rows.Width + 4L * rows.Heads);
            return mixed * tokens * sizeof(float);
        }
    }

    internal long RetainedBytes(TransformerShape model, int tokens, LayerRange layers, int groupSize)
    {
        checked
        {
            // Attention and feed-forward each use an independent mixer.
            long mixed = 2L * Math.Min(layers.Count, groupSize) * (5L * model.StateWidth + 2L * Rank + 2L * Count);
            if (Lexical is { } rows)
                mixed += Math.Min(rows.CountIn(layers), groupSize) * (9L * model.StateWidth + rows.Width + 5L * Count);
            return mixed * tokens * sizeof(float);
        }
    }

    internal long FinalElements(int width) => checked((long)width * Count * (1L + 2L * Rank));

    // Both branch mixers and the optional n-gram injection precede the broadcast.
    // The row tables stay on disk, while their I64 addressing tables stay in RAM.
    internal long TensorElements(TransformerShape model, bool stream)
    {
        checked
        {
            long state = model.StateWidth;
            long mixers = state * (stream ? 1 : 1L + 2L * Rank + Count) * 2 * model.Layers;
            if (Lexical is not { } rows) return mixers;
            long injection = state * (3L + rows.Kernel);
            if (!stream) injection += (state + model.Width) * rows.Width;
            return mixers + rows.Layers.LongLength * injection;
        }
    }

    internal long TensorBytes(TransformerShape model, Workload job)
    {
        checked
        {
            long persistent = (model.StateWidth + (long)Count) * job.ChunkTokens * job.WeightBytes * job.EvaluationSlots;
            if (Lexical is not { } rows) return persistent;
            long indices = rows.Layers.LongLength * (rows.Order + 2L * rows.Heads) * sizeof(long);
            return persistent + indices + 4L * model.LookupBytes * job.ChunkTokens;
        }
    }
}
