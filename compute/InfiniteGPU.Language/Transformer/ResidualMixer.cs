using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Mix independent residual streams before an operator and distribute its
/// output back to the streams. The terminal reduction omits the injection projection.</summary>
internal sealed class ResidualMixer(IGatedWeights weights, string prefix, int hidden, int streams, double epsilon)
{
    private readonly string _normalization = prefix + "hc_norm.weight";
    private readonly string _down = prefix + "input_mix_weight_down";
    private readonly string _up = prefix + "input_mix_weight_up";
    private readonly string _inject = prefix + "block_inject_weight";

    internal (Tensor Input, Tensor Injection) Split(Tensor state, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var normalized = Normalize(state, weights[_normalization], hidden, epsilon);
        var input = Mix(normalized, ct);
        var gate = DecodeVectors.Injection(weights.Project(normalized, _inject, ct), streams);
        return (input.MoveToOuterDisposeScope(), gate.MoveToOuterDisposeScope());
    }

    internal Tensor Finish(Tensor state, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var normalized = Normalize(state, weights[_normalization], hidden, epsilon);
        return Mix(normalized, ct).MoveToOuterDisposeScope();
    }

    private Tensor Mix(Tensor normalized, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var rank = nn.functional.silu(weights.Project(normalized, _down, ct).div_(streams));
        var factors = weights.Project(rank, _up, ct).sigmoid();
        return DecodeVectors.Mix(factors, normalized, streams, hidden).MoveToOuterDisposeScope();
    }

    internal static Tensor Merge(Tensor state, Tensor update, Tensor injection)
    {
        using var scope = NewDisposeScope();
        var scaled = update.unsqueeze(1) * injection.unsqueeze(-1);
        return scaled.flatten(1).add_(state).MoveToOuterDisposeScope();
    }

    // One variance per stream, with a different scale for every coordinate. StageWeights
    // has already applied the checkpoint's unit offset. Multiplication precedes the final cast.
    internal static Tensor Normalize(Tensor state, Tensor weight, int hidden, double epsilon)
    {
        using var scope = NewDisposeScope();
        if (RmsNormalization.TryStreams(state, weight, hidden, epsilon) is { } direct)
            return direct.MoveToOuterDisposeScope();
        var rows = state.reshape(-1, hidden).to_type(ScalarType.Float32);
        var output = DecoderBlock.Normalize(rows, null, epsilon).view(state.shape);
        return output.mul_(weight).to_type(state.dtype).MoveToOuterDisposeScope();
    }
}
