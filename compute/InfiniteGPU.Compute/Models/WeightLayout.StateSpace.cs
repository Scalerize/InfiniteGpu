using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public static partial class WeightLayout
{
    private static TensorComponent SelectiveProjection(ReadOnlySpan<char> role, ReadOnlySpan<char> field) => role switch
    {
        "norm" => TensorComponent.Shared,
        "mixer.in_proj" => TensorComponent.StateInput,
        "mixer.conv1d" => TensorComponent.StateFilter,
        "mixer.dt_proj" => TensorComponent.FeedForwardRows,
        "mixer" when field is "A_log" or "D" => TensorComponent.FeedForwardRows,
        "mixer.x_proj" => TensorComponent.FeedForwardInputs,
        "mixer.out_proj" => field is "bias" ? TensorComponent.Leader : TensorComponent.FeedForwardInputs,
        _ => throw TensorSource.Invalid()
    };

    private static IEnumerable<TensorShape> Selective(TransformerShape model, SelectiveStateGeometry state,
        LayerRange layers, bool returnToEmbedding)
    {
        long width = model.Width, channels = model.Expansion;
        if (layers.Start == 0) yield return new(state.Tokens, [model.Vocabulary, width]);
        for (int i = layers.Start; i < layers.End; i++)
        {
            string layer = FormattableString.Invariant($"{model.LayerPrefix}{i}.");
            yield return new(layer + "norm.weight", [width]);
            string mixer = layer + "mixer.";
            yield return new(mixer + "in_proj.weight", [channels * 2, width]);
            if (state.Bias) yield return new(mixer + "in_proj.bias", [channels * 2]);
            yield return new(mixer + "conv1d.weight", [channels, 1, state.Kernel]);
            if (state.ConvolutionBias) yield return new(mixer + "conv1d.bias", [channels]);
            yield return new(mixer + "x_proj.weight", [state.Projected, channels]);
            yield return new(mixer + "dt_proj.weight", [channels, state.Rank]);
            yield return new(mixer + "dt_proj.bias", [channels]);
            yield return new(mixer + "A_log", [channels, state.States]);
            yield return new(mixer + "D", [channels]);
            yield return new(mixer + "out_proj.weight", [width, channels]);
            if (state.Bias) yield return new(mixer + "out_proj.bias", [width]);
        }
        if (layers.End != model.Layers) yield break;
        yield return new(state.Normalization, [width]);
        if (!model.Tied) yield return new(model.HeadName, [model.Vocabulary, width]);
        else if (layers.Start != 0 && !returnToEmbedding) yield return new(state.Tokens, [model.Vocabulary, width]);
    }
}
