using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Relative attention checkpoints absorb query scaling in the learned projection.
/// The pre-normalization and feed-forward equations are independent of cache placement.</summary>
internal static class RelativeBlock
{
    internal static Tensor Normalize(Tensor input, Tensor scale, double epsilon)
    {
        if (RmsNormalization.TryForward(input, scale, epsilon, out var output)) return output;
        using var scope = NewDisposeScope();
        return (input * (input.square().mean([-1], keepdim: true) + epsilon).rsqrt() * scale).MoveToOuterDisposeScope();
    }

    internal static Tensor Project<T>(T weights, Tensor input, string prefix, bool gated, string activation)
        where T : ISequenceWeights
    {
        using var scope = NewDisposeScope();
        Tensor hidden;
        if (gated)
        {
            var (gate, other) = weights.Pair(input, prefix + "wi_0", prefix + "wi_1");
            hidden = Pointwise.Activate(gate, activation).mul_(other);
        }
        else hidden = Pointwise.Activate(weights.Linear(input, prefix + "wi"), activation);
        return weights.Linear(hidden, prefix + "wo").MoveToOuterDisposeScope();
    }

    internal static Tensor ScaleQuery(Tensor query, long width) => query.mul_(Math.Sqrt(width));
}
