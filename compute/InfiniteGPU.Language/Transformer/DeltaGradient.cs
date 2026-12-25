using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>First-order gradient of a gated delta recurrence. All state, checkpoints and vector
/// products stay on the input device. The frozen projection and attention gates are ordinary
/// differentiable operations outside this node.</summary>
internal sealed class DeltaGradient : autograd.SingleTensorFunction<DeltaGradient>
{
    public override string Name => nameof(DeltaGradient);

    internal static Tensor Update(Tensor q, Tensor k, Tensor v, Tensor decay, Tensor beta, int segment,
        FrozenMatrix.GradientStep step)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(segment);
        step.Cancellation.ThrowIfCancellationRequested();
        var result = apply(q, k, v, decay, beta, Math.Min(segment, checked((int)q.size(0))), step);
        if (!step.Cancellation.IsCancellationRequested) return result;
        result.Dispose();
        throw new OperationCanceledException(step.Cancellation);
    }

    public override Tensor forward(autograd.AutogradContext ctx, params object[] vars)
    {
        using var scope = NewDisposeScope();
        var q = (Tensor)vars[0];
        var k = (Tensor)vars[1];
        var v = (Tensor)vars[2];
        var decay = (Tensor)vars[3];
        var beta = (Tensor)vars[4];
        int segment = (int)vars[5];
        var step = (FrozenMatrix.GradientStep)vars[6];
        var state = zeros(q.size(1), q.size(2), v.size(2), q.dtype, q.device);
        var checkpoints = empty((q.size(0) - 1) / segment, q.size(1), q.size(2), v.size(2), q.dtype, q.device);
        Tensor output;
        try { output = DeltaAttention.Update(q, k, v, decay, beta, state, step.Cancellation, checkpoints, segment); }
        catch (OperationCanceledException) when (step.Cancellation.IsCancellationRequested)
        {
            // Let TorchSharp finish registering and releasing its autograd node before the
            // caller exits with cancellation. No output of this branch reaches the model.
            return empty(0, dtype: v.dtype, device: v.device).MoveToOuterDisposeScope();
        }
        ctx.save_data("segment", segment);
        ctx.save_data(nameof(FrozenMatrix.GradientStep), step);
        ctx.save_for_backward([q, k, v, decay, beta, checkpoints.MoveToOuterDisposeScope()]);
        return output.MoveToOuterDisposeScope();
    }

    public override List<Tensor> backward(autograd.AutogradContext ctx, Tensor grad_output)
    {
        using var scope = NewDisposeScope();
        var step = (FrozenMatrix.GradientStep)ctx.get_data(nameof(FrozenMatrix.GradientStep));
        int segment = (int)ctx.get_data("segment");
        var saved = ctx.get_saved_variables();
        var (q, k, v, decay, beta, checkpoints) = (saved[0], saved[1], saved[2], saved[3], saved[4], saved[5]);
        var dq = empty_like(q);
        var dk = empty_like(k);
        var dv = empty_like(v);
        var dd = empty_like(decay);
        var db = empty_like(beta);
        var states = empty(segment, q.size(1), q.size(2), v.size(2), q.dtype, q.device);
        var adjoint = zeros(q.size(1), q.size(2), v.size(2), q.dtype, q.device);

        for (long block = checkpoints.size(0); block >= 0; --block)
        {
            using var part = NewDisposeScope();
            long start = block * segment, length = Math.Min(segment, q.size(0) - start);
            var prior = block == 0 ? null : checkpoints.select(0, block - 1);
            for (long i = 0; i < length; ++i)
            {
                if (step.Cancellation.IsCancellationRequested) return [null!, null!, null!, null!, null!, null!, null!];
                using var replay = NewDisposeScope();
                var current = states.select(0, i);
                var previous = i == 0 ? prior : states.select(0, i - 1);
                if (previous is null) current.zero_();
                else current.copy_(previous);
                DeltaAttention.Advance(k, v, decay, beta, start + i, current);
            }
            for (long i = length - 1; i >= 0; --i)
            {
                if (step.Cancellation.IsCancellationRequested) return [null!, null!, null!, null!, null!, null!, null!];
                using var row = NewDisposeScope();
                long t = start + i;
                var previous = i == 0 ? prior : states.select(0, i - 1);
                var key = k.select(0, t).unsqueeze(1);
                var output = grad_output.select(0, t);
                var scale = decay.select(0, t).view(-1, 1, 1);
                var gate = beta.select(0, t).unsqueeze(-1);

                // S = d P + k [b (v - k^T d P)]^T, y = q^T S. Accumulate dL/dS from the
                // current output and future tokens, then propagate it through both uses of k.
                dq.select(0, t).copy_(states.select(0, i).bmm(output.unsqueeze(-1)).squeeze(-1));
                adjoint.addcmul_(q.select(0, t).unsqueeze(-1), output.unsqueeze(1), 1);
                var update = key.bmm(adjoint).squeeze(1);
                var residual = previous is null ? v.select(0, t) :
                    v.select(0, t) - key.bmm(previous).squeeze(1) * scale.squeeze(-1);
                db.select(0, t).copy_((update * residual).sum(-1));
                var value = dv.select(0, t).copy_(update * gate);
                var keyGradient = adjoint.bmm((gate * residual).unsqueeze(-1)).squeeze(-1);
                if (previous is null) dd.select(0, t).zero_();
                else
                {
                    keyGradient.sub_(previous.bmm(value.unsqueeze(-1)).squeeze(-1) * scale.squeeze(-1));
                    adjoint.addcmul_(key.transpose(1, 2), value.unsqueeze(1), -1);
                    dd.select(0, t).copy_((adjoint * previous).flatten(1).sum(-1));
                    adjoint.mul_(scale);
                }
                dk.select(0, t).copy_(keyGradient);
            }
        }
        return [dq.MoveToOuterDisposeScope(), dk.MoveToOuterDisposeScope(), dv.MoveToOuterDisposeScope(),
            dd.MoveToOuterDisposeScope(), db.MoveToOuterDisposeScope(), null!, null!];
    }
}
