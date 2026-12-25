using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Separate norms around each residual branch, with independent rotations for
/// sliding attention. Scales are logical values, independent of the weight container.</summary>
public sealed record ResidualNormalization(bool QueryKeyNorm, string Activation, double EmbeddingScale,
    double QueryScale, double LocalTheta, RotaryScaling? LocalScaling, bool UnitOffset,
    double? AttentionCap = null, double? FinalCap = null)
{
    internal const string Implementation = "normalized_rotary";

    internal void Validate(TransformerShape model)
    {
        static bool Invalid(double? cap) => cap is { } value && (!(value > 0) || !double.IsFinite(value));

        if (Invalid(AttentionCap) || Invalid(FinalCap) || model.Delta != null || model.Absolute != null || model.Hybrid != null || model.Gated != null ||
            model.Experts != null || model.QueryKeyNorm != QueryKeyNorm || model.OutputBias || model.AttentionBias ||
            model.FeedForwardBias || Activation is not ("gelu" or "gelu_new" or "gelu_pytorch_tanh" or "silu") ||
            !double.IsFinite(QueryScale) || QueryScale <= 0 || !double.IsFinite(EmbeddingScale) || EmbeddingScale <= 0 ||
            !double.IsFinite(LocalTheta) || LocalTheta < 1)
            throw new InvalidDataException(TensorProgram.Incomplete);
        LocalScaling?.Validate();
    }
}
