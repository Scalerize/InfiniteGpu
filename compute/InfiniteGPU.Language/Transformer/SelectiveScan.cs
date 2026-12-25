using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>A diagonal state transition with a different time step for each input channel.</summary>
internal static class SelectiveScan
{
    internal static Tensor Apply(Tensor input, Tensor step, Tensor write, Tensor read, Tensor decay, Tensor? history,
        FrozenMatrix.GradientStep? gradient, int segment, CancellationToken ct)
    {
        if (history is null && gradient is not null && is_grad_enabled())
            return SelectiveGradient.Apply(input, step, write, read, decay, segment, gradient);
        using var scope = NewDisposeScope();
        var state = history ?? zeros_like(decay);
        return Forward(input, step, write, read, decay, state, ct).MoveToOuterDisposeScope();
    }

    internal static Tensor Forward(Tensor input, Tensor step, Tensor write, Tensor read, Tensor decay, Tensor state,
        CancellationToken ct, Tensor? boundaries = null, int segment = 0)
    {
        using var scope = NewDisposeScope();
        var result = empty_like(input);
        for (long t = 0; t < input.size(0); t++)
        {
            ct.ThrowIfCancellationRequested();
            using var row = NewDisposeScope();
            if (boundaries is not null && t > 0 && t % segment == 0)
                boundaries.select(0, t / segment - 1).copy_(state);
            Advance(input, step, write, decay, t, state);
            result.select(0, t).copy_(state.matmul(read.select(0, t)));
        }
        return result.MoveToOuterDisposeScope();
    }

    internal static void Advance(Tensor input, Tensor step, Tensor write, Tensor decay, long row, Tensor state)
    {
        var dt = step.select(0, row).unsqueeze(1);
        state.mul_((dt * decay).exp_());
        state.addcmul_(dt * input.select(0, row).unsqueeze(1), write.select(0, row).unsqueeze(0), 1);
    }
}
