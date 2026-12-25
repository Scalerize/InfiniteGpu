using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>First-order gradient for selective propagation through a frozen diagonal transition.
/// Only segment boundaries survive the forward pass. Replay one segment during backward.</summary>
internal sealed class SelectiveGradient : autograd.SingleTensorFunction<SelectiveGradient>
{
    public override string Name => nameof(SelectiveGradient);

    internal static Tensor Apply(Tensor input, Tensor step, Tensor write, Tensor read, Tensor decay, int segment,
        FrozenMatrix.GradientStep gradient)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(segment);
        gradient.Cancellation.ThrowIfCancellationRequested();
        var result = apply(input, step, write, read, decay, Math.Min(segment, checked((int)input.size(0))), gradient);
        if (!gradient.Cancellation.IsCancellationRequested) return result;
        result.Dispose();
        throw new OperationCanceledException(gradient.Cancellation);
    }

    public override Tensor forward(autograd.AutogradContext ctx, params object[] vars)
    {
        using var scope = NewDisposeScope();
        var input = (Tensor)vars[0];
        var step = (Tensor)vars[1];
        var write = (Tensor)vars[2];
        var read = (Tensor)vars[3];
        var decay = (Tensor)vars[4];
        int segment = (int)vars[5];
        var gradient = (FrozenMatrix.GradientStep)vars[6];
        var checkpoints = empty((input.size(0) - 1) / segment, decay.size(0), decay.size(1), decay.dtype, decay.device);
        Tensor output;
        try
        {
            output = SelectiveScan.Forward(input, step, write, read, decay, zeros_like(decay),
                gradient.Cancellation, checkpoints, segment);
        }
        catch (OperationCanceledException) when (gradient.Cancellation.IsCancellationRequested)
        {
            // Complete TorchSharp's registration before propagating cancellation to the caller.
            return empty(0, dtype: input.dtype, device: input.device).MoveToOuterDisposeScope();
        }
        ctx.save_data("segment", segment);
        ctx.save_data(nameof(FrozenMatrix.GradientStep), gradient);
        ctx.save_for_backward([input, step, write, read, decay, checkpoints.MoveToOuterDisposeScope()]);
        return output.MoveToOuterDisposeScope();
    }

    public override List<Tensor> backward(autograd.AutogradContext ctx, Tensor grad_output)
    {
        using var scope = NewDisposeScope();
        var gradient = (FrozenMatrix.GradientStep)ctx.get_data(nameof(FrozenMatrix.GradientStep));
        int segment = (int)ctx.get_data("segment");
        var saved = ctx.get_saved_variables();
        var (input, step, write, read, decay, checkpoints) = (saved[0], saved[1], saved[2], saved[3], saved[4], saved[5]);
        var dx = empty_like(input);
        var dt = empty_like(step);
        var db = empty_like(write);
        var dc = empty_like(read);
        var states = empty(segment, decay.size(0), decay.size(1), decay.dtype, decay.device);
        var adjoint = zeros_like(decay);

        for (long block = checkpoints.size(0); block >= 0; --block)
        {
            using var part = NewDisposeScope();
            long start = block * segment, length = Math.Min(segment, input.size(0) - start);
            var prior = block == 0 ? null : checkpoints.select(0, block - 1);
            for (long i = 0; i < length; i++)
            {
                if (gradient.Cancellation.IsCancellationRequested) return [null!, null!, null!, null!, null!, null!, null!];
                using var replay = NewDisposeScope();
                var current = states.select(0, i);
                var previous = i == 0 ? prior : states.select(0, i - 1);
                if (previous is null) current.zero_();
                else current.copy_(previous);
                SelectiveScan.Advance(input, step, write, decay, start + i, current);
            }
            for (long i = length - 1; i >= 0; --i)
            {
                if (gradient.Cancellation.IsCancellationRequested) return [null!, null!, null!, null!, null!, null!, null!];
                using var row = NewDisposeScope();
                long t = start + i;
                var previous = i == 0 ? prior : states.select(0, i - 1);
                var value = input.select(0, t);
                var rate = step.select(0, t);
                var output = grad_output.select(0, t);
                dc.select(0, t).copy_(output.matmul(states.select(0, i)));
                adjoint.addcmul_(output.unsqueeze(1), read.select(0, t).unsqueeze(0), 1);

                // S = exp(rate A) * previous + (rate x) B. The rate contributes through both terms.
                var update = adjoint.matmul(write.select(0, t));
                dx.select(0, t).copy_(update * rate);
                db.select(0, t).copy_((rate * value).matmul(adjoint));
                var rateGradient = dt.select(0, t).copy_(update * value);
                if (previous is null) continue;
                adjoint.mul_((rate.unsqueeze(1) * decay).exp_());
                rateGradient.add_((adjoint * previous * decay).sum(-1));
            }
        }
        return [dx.MoveToOuterDisposeScope(), dt.MoveToOuterDisposeScope(), db.MoveToOuterDisposeScope(),
            dc.MoveToOuterDisposeScope(), null!, null!, null!];
    }
}
