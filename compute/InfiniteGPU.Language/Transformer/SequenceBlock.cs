using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

internal interface ISequenceWeights
{
    Tensor Linear(Tensor input, string prefix);
    (Tensor, Tensor) Pair(Tensor input, string first, string second);
    Tensor Norm(Tensor input, string prefix, double epsilon);
}

/// <summary>Identical residual and normalization equations for local sequence models,
/// encoder layers and cached decoder stages. Projection storage belongs to the caller.</summary>
internal readonly record struct SequenceBlock(bool PreNorm, double Epsilon, string Activation)
{
    internal Tensor Input<T>(T weights, Tensor x, string norm) where T : ISequenceWeights =>
        PreNorm ? weights.Norm(x, norm, Epsilon) : x;

    internal Tensor Residual<T>(T weights, Tensor x, Tensor update, string norm) where T : ISequenceWeights
    {
        var next = x + update;
        return PreNorm ? next : weights.Norm(next, norm, Epsilon);
    }

    internal Tensor FeedForward<T>(T weights, Tensor x, string root) where T : ISequenceWeights
    {
        using var scope = NewDisposeScope();
        return Residual(weights, x, Project(weights, x, root), root + "final_layer_norm").MoveToOuterDisposeScope();
    }

    internal Tensor Project<T>(T weights, Tensor x, string root) where T : ISequenceWeights
    {
        string norm = root + "final_layer_norm";
        var input = Input(weights, x, norm);
        var y = Pointwise.Activate(weights.Linear(input, root + "fc1"), Activation);
        return weights.Linear(y, root + "fc2");
    }
}
