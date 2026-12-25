using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Diagonal selective recurrence with a causal depthwise filter and input-dependent rates.</summary>
public sealed record SelectiveStateGeometry(string Root, int States, int Rank, int Kernel, bool Bias, bool ConvolutionBias, bool FloatResidual)
{
    internal const string Implementation = "selective_state_space";
    [JsonIgnore] public string Tokens => Root + "embeddings.weight";
    [JsonIgnore] public string Normalization => Root + "norm_f.weight";
    [JsonIgnore] public int Projected => checked(Rank + 2 * States);

    internal void Validate(TransformerShape model)
    {
        if (Root == null || Root.Length > 0 && (!Root.EndsWith('.') ||
                Root.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.'))) ||
            States < 1 || Rank < 1 || Kernel < 1 || (long)Rank + 2L * States > int.MaxValue ||
            model.Expansion > int.MaxValue / 2 || model.Heads != 0 || model.KeyValueHeads != 0 || model.HeadWidth != 0 ||
            model.Hybrid != null || model.Delta != null || model.Absolute != null || model.Gated != null ||
            model.CrossAttention != null || model.Tower != null || model.Experts != null || model.Residuals != null ||
            model.Scaling != null || model.Axes != null || model.PartialRotation != null || model.WindowPattern != null ||
            model.SlidingWindow != 0 || model.QueryKeyNorm || model.AttentionBias || model.OutputBias ||
            model.FeedForwardBias || model.Storage is { AdjacentRotary: true })
            throw new InvalidDataException(TensorProgram.Incomplete);
        _ = model.BlockElements;
    }

    internal long BlockElements(long width, long channels) => checked(
        width + channels * (3 * width + States + Kernel + Projected + Rank + 2) +
        (Bias ? 2 * channels + width : 0) + (ConvolutionBias ? channels : 0));

    internal long RecurrentBytes(long channels, int precision) =>
        checked(channels * (States * (long)sizeof(float) + (Kernel - 1L) * precision));

    internal long Workspace(TransformerShape model, long tokens)
    {
        long channels = model.Expansion;
        // The recurrence sees one row at a time. Never expand all rates to [tokens, channels, states].
        return checked((tokens * (4L * model.Width + 10 * channels + 2L * Projected)
            + channels * (6L * States + 2L * Kernel)) * sizeof(float));
    }

    internal long TrainingBytes(TransformerShape model, int tokens, LayerRange layers, int groupSize = int.MaxValue)
    {
        int count = Math.Min(layers.Count, groupSize);
        long slots = RecurrentCheckpoints.Layout(tokens, count).States;
        return checked((slots * model.Expansion * States +
            (long)tokens * count * (8L * model.Expansion + 2L * Projected)) * sizeof(float));
    }
}
