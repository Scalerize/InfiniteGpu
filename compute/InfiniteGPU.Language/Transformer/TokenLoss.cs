using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Mean cross entropy over supervised rows. Input validation and next-token alignment
/// belong to the stage. There is one valid target per row and no dense one-hot target.</summary>
internal static class TokenLoss
{
    internal static float Backward(Tensor logits, Tensor targets, double weight, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        Tensor derivative;
        float loss;
        using (no_grad())
        {
            // Reuse the log probabilities for dL/dlogits. This avoids allocating a sparse NLL
            // gradient and another full matrix for log_softmax backward on a wide vocabulary.
            derivative = logits.log_softmax(1);
            loss = F.nll_loss(derivative, targets).item<float>();
            if (!float.IsFinite(loss)) throw new ArithmeticException("Invalid cross entropy.");
            ct.ThrowIfCancellationRequested();
            long count = targets.size(0);
            float scale = (float)weight / count;
            derivative.exp_().mul_(scale);
            var correction = full([count, 1], -scale, dtype: derivative.dtype, device: derivative.device);
            derivative.scatter_add_(1, targets.unsqueeze(1), correction);
        }
        ct.ThrowIfCancellationRequested();
        logits.backward([derivative]);
        ct.ThrowIfCancellationRequested();
        return loss;
    }
}
