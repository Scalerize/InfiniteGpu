using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

internal static class Neural
{
    internal static Tensor Activate(Tensor x, string name) => InfiniteGPU.Language.Numerics.Pointwise.Activate(x, name);

    internal static Tensor Attention(Tensor query, Tensor key, Tensor value, int heads, Tensor? bias = null, bool causal = false)
    {
        using var scope = NewDisposeScope();
        long width = query.size(-1) / heads;
        Tensor Split(Tensor input) => input.view(input.size(0), input.size(1), heads, width).transpose(1, 2);
        var output = nn.functional.scaled_dot_product_attention(Split(query), Split(key), Split(value), bias, 0, causal);
        return output.transpose(1, 2).reshape(query.shape).MoveToOuterDisposeScope();
    }

    // Every query sees the complete grid. Only its output rows and the temporary score matrix
    // depend on the tile, including when a native CPU implementation falls back to dense SDPA.
    internal static Tensor AttentionRows(Tensor query, Tensor key, Tensor value, int heads, int tile, CancellationToken ct,
        Func<long, long, Tensor>? bias = null)
    {
        return TransformRows(query, tile, ct,
            (part, first) => Attention(part, key, value, heads, bias?.Invoke(first, part.size(1))));
    }

    internal static Tensor CausalRows(Tensor query, Tensor key, Tensor value, int heads, int tile, CancellationToken ct)
    {
        long length = query.size(1);
        if (length <= tile) return Attention(query, key, value, heads, causal: true);
        return AttentionRows(query, key, value, heads, tile, ct,
            (first, rows) => full(new[] { rows, length }, float.NegativeInfinity).triu(first + 1));
    }

    // Only the query or feed-forward rows are sliced. Keys, values and absolute offsets
    // are unchanged, including on the shorter final tile.
    internal static Tensor TransformRows(Tensor input, int tile, CancellationToken ct, Func<Tensor, long, Tensor> transform)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tile);
        long length = input.size(1);
        if (length <= tile) return transform(input, 0);
        var result = empty_like(input);
        for (long first = 0; first < length; first += tile)
        {
            ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            long rows = Math.Min(tile, length - first);
            var part = transform(input.narrow(1, first, rows), first);
            result.narrow(1, first, rows).copy_(part);
        }
        return result;
    }

    internal static Tensor Unit(Tensor x) => x / x.square().sum(-1, keepdim: true).sqrt().clamp_min(1e-12);

    internal static float[] Floats(Tensor x)
    {
        using var scope = NewDisposeScope();
        var values = x.to_type(ScalarType.Float32).contiguous();
        return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(values.bytes).ToArray();
    }
}
