using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Apply a score transform before the causal mask or vocabulary reduction.
/// The input is a fresh matrix product. Only tanh's unscaled output is needed by autograd.</summary>
internal static class ScoreCap
{
    internal static Tensor Apply(Tensor scores, (double Multiplier, double Cap)? scale)
    {
        if (scale is not { } transform) return scores;
        var normalized = scores.mul_(transform.Multiplier / transform.Cap).tanh_();
        return normalized.requires_grad ? normalized * transform.Cap : normalized.mul_(transform.Cap);
    }

    internal static Tensor Attention(Tensor queries, Tensor keys, Tensor values, Tensor? mask, bool causal, double? cap)
    {
        if (cap is not { } bound) return F.scaled_dot_product_attention(queries, keys, values, mask, 0, causal);

        // Fold the query group into the row dimension, keeping a single copy of each KV head.
        using var scope = NewDisposeScope();
        long kv = queries.size(0), rows = queries.size(2), width = queries.size(3);
        var q = queries.reshape(kv, -1, width);
        var k = keys.select(1, 0);
        var v = values.select(1, 0);
        var product = q.bmm(k.transpose(1, 2)).view(-1, rows, k.size(1));
        // Keep the scale, tanh and softmax in FP32 before rounding the probabilities once.
        var scores = Apply(product.to_type(ScalarType.Float32), (1 / Math.Sqrt(width), bound));
        // Mask after tanh, otherwise negative infinity would become a finite weight.
        if (mask is not null) scores.add_(mask);
        else if (causal && rows > 1)
            scores.add_(full(new long[] { rows, rows }, float.NegativeInfinity, dtype: scores.dtype, device: q.device).triu_(1));
        var probabilities = scores.softmax(-1, ScalarType.Float32).to_type(q.dtype);
        return probabilities.view(kv, -1, k.size(1)).bmm(v).view(queries.shape).MoveToOuterDisposeScope();
    }
}
