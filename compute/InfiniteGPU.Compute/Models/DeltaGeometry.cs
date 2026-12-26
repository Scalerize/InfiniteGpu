using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>A sequence of exact causal attention and gated delta-rule updates. The recurrent state
/// for a linear block depends on the number of heads and channels, not on the prompt length.</summary>
public sealed record DeltaGeometry(string Pattern, int KeyHeads, int ValueHeads, int Channels,
    int Kernel, int RotaryChannels, bool JointProjection = true, bool JointRates = true)
{
    public string Prefix { get; init; } = "model.";
    public bool RawParameters { get; init; }
    public bool SigmoidGate { get; init; }
    public ResidualStreams? Streams { get; init; }
    public GroupedKeyIndex? Index { get; init; }
    public bool Indexed(int layer) => Pattern[layer] == 'i';
    /// <summary>A channels-last export has already applied the unit offset to its RMS coefficients.</summary>
    public bool ChannelsLast { get; init; }
    /// <summary>Joint input and rate projections interleave their parts per key head.</summary>
    public bool GroupedProjections { get; init; }
    [JsonIgnore] public int KeyWidth => checked(KeyHeads * Channels);
    [JsonIgnore] public int ValueWidth => checked(ValueHeads * Channels);
    [JsonIgnore] public int ConvWidth => checked(2 * KeyWidth + ValueWidth);
    public bool Recurrent(int layer) => Pattern[layer] == 'r';

    // Attention only. The two layer norms and the feed-forward branch are counted by the
    // surrounding block. Convolution filters and normalization coefficients stay resident.
    internal long TensorElements(TransformerShape model, bool stream)
    {
        if (model.Heads == 0) return 0;
        checked
        {
            long recurrent = Pattern.AsSpan().Count('r');
            long linear = (long)ConvWidth * Kernel + 2L * ValueHeads + Channels;
            long causal = 2L * model.HeadWidth;
            if (!stream)
            {
                linear += (long)model.Width * (ConvWidth + 2L * ValueWidth + 2L * ValueHeads);
                causal += (long)model.Width * (3L * model.QueryWidth + 2L * model.KeyValueWidth);
            }
            return recurrent * linear + (model.Layers - recurrent) * causal;
        }
    }

    internal void Validate(TransformerShape model)
    {
        if (string.IsNullOrEmpty(Prefix) || !Prefix.EndsWith('.') || Prefix.Any(char.IsControl) ||
            Pattern == null || Pattern.Length != model.Layers || Pattern.Any(c => c is not ('r' or 'a' or 'i')) ||
            Pattern.Contains('i') != (Index != null) ||
            KeyHeads < 1 || ValueHeads < 1 || ValueHeads % KeyHeads != 0 || Channels < 1 || Kernel < 1 ||
            RotaryChannels <= 0 || RotaryChannels > model.HeadWidth || (RotaryChannels & 1) != 0 ||
            !model.QueryKeyNorm || model.OutputBias || model.FeedForwardBias || model.AttentionBias ||
            ChannelsLast && !RawParameters || GroupedProjections && !JointRates || model.Absolute != null || model.Gated != null)
            throw new InvalidDataException(TensorProgram.Incomplete);
        _ = checked(ConvWidth + ValueWidth);
        Streams?.Validate(model);
        Index?.Validate(model);
    }

    public long Workspace(TransformerShape shape, long tokens)
    {
        // Causal convolution, current keys and values, output gate, float32 state update and scratch.
        long grouping = GroupedProjections ? 2L * ValueHeads + (JointProjection ? ConvWidth + (long)ValueWidth : 0) : 0;
        return checked((tokens * (4L * shape.Width + 4L * ConvWidth + 6L * ValueWidth + grouping) +
            2L * ValueWidth * Channels + (long)ConvWidth * Kernel) * sizeof(float));
    }

    internal long AuxiliaryStateBytes(TransformerShape model, Workload job, LayerRange layers)
    {
        checked
        {
            long bytes = 0;
            if (Index != null && layers.Slice is not { Index: > 0 } && Index.RequiresSelection(job.ContextTokens))
            {
                int count = Pattern.AsSpan(layers.Start, layers.Count).Count('i');
                bytes = count * Index.HistoryBytes(model, job);
            }
            if (layers.Slice is not { Index: > 0 } && Streams?.Lexical is { } rows)
            {
                bytes += (long)rows.CountIn(layers) * rows.History * model.StateWidth * job.WeightBytes;
                if (layers.Start == 0) bytes += (long)(rows.Order - 1) * sizeof(int);
            }
            return bytes * job.EvaluationSlots;
        }
    }

    internal long AuxiliaryWorkspace(TransformerShape model, Workload job, LayerRange layers)
    {
        checked
        {
            long bytes = layers.Slice is { Index: > 0 } ? 0 : Streams?.Workspace(model, job.ChunkTokens, layers) ?? 0;
            if (Index != null && layers.Slice is not { Heads: 0 } && Pattern.AsSpan(layers.Start, layers.Count).Contains('i'))
                bytes += Index.Workspace(model, job, layers.Slice is { Index: > 0 });
            return bytes;
        }
    }

    internal long RecurrentBytes(int precision) => checked((long)ValueWidth * Channels * sizeof(float) +
        (long)ConvWidth * (Kernel - 1) * precision);

    // Every layer retains one state per complete segment except the last. A single
    // segment of states is live during replay. The same stride is used even for packed
    // sequences so their combined checkpoint count cannot exceed the chunk's bound.
    public (int Segment, int States) Replay(int tokens, LayerRange layers, int groupSize = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tokens);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(groupSize);
        int recurrent = Math.Min(Pattern.AsSpan(layers.Start, layers.Count).Count('r'), groupSize);
        return RecurrentCheckpoints.Layout(tokens, recurrent);
    }

    internal long TrainingBytes(TransformerShape model, int tokens, LayerRange layers, int groupSize = int.MaxValue)
    {
        checked
        {
            int recurrent = Pattern.AsSpan(layers.Start, layers.Count).Count('r');
            long attention = Math.Min(layers.Count - recurrent, groupSize) * 2L * model.QueryWidth;
            recurrent = Math.Min(recurrent, groupSize);
            // Convolution, normalized Q/K, values, rate parameters and the output gate
            // stay in the graph independently of the checkpointed FP32 state matrices.
            long projected = recurrent * (4L * ConvWidth + 8L * ValueWidth + 6L * ValueHeads);
            long states = (long)Replay(tokens, layers, groupSize).States * ValueWidth * Channels;
            long mixed = Streams?.RetainedBytes(model, tokens, layers, groupSize) ?? 0;
            return (states + tokens * (projected + attention)) * sizeof(float) + mixed;
        }
    }
}
