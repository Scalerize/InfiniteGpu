using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

internal sealed class LatentIndexer(StageWeights weights, string key, LatentAttentionGeometry shape,
    AdaptiveMatrix? matrix, IFrozenLinearDevice? device)
{
    private readonly GroupedKeyIndex _index = shape.Index!;
    private readonly FrozenMatrix _query = weights.Projection(key + "wq_b.weight");
    private readonly FrozenMatrix _key = weights.Projection(key + "wk.weight");
    private readonly FrozenMatrix _heads = weights.Projection(key + "weights_proj.weight");
    private readonly Tensor _scale = weights[key + "k_norm.weight"];
    private readonly Tensor _bias = weights[key + "k_norm.bias"];

    internal KeySelection? Select(Tensor input, Tensor reduced, RotaryTable rotation, LayerCache cache,
        int position, int count, CancellationToken ct)
    {
        if (!_index.RequiresSelection(cache.Context)) return null;
        using var scope = NewDisposeScope();
        int dim = _index.Channels;
        var raw = _key.Project(input, null, ct, matrix, device);
        var normalized = nn.functional.layer_norm(raw.to_type(ScalarType.Float32), [(long)dim],
            _scale.to_type(ScalarType.Float32), _bias.to_type(ScalarType.Float32), 1e-6).to_type(input.dtype);
        var keyRows = Rotate(normalized.unsqueeze(0)).squeeze(0);
        var history = cache.IndexHistory.Append(keyRows, position, cache.Context);
        if (!_index.RequiresSelection(position + count)) return null;
        var q = _query.Project(reduced, null, ct, matrix, device).view(count, _index.Heads, dim);
        var queries = Rotate(q.transpose(0, 1)).transpose(0, 1);
        // Dot products use ReLU before the signed head weights. The common
        // positive attention and head scale factors do not affect the top-k.
        var importance = _heads.ProjectFloat(input, ct, matrix, device);
        return KeySelection.Rank(queries, history, position, _index, ct, importance);

        Tensor Rotate(Tensor x)
        {
            var rotated = LatentAttention.Rotate(x.narrow(2, 0, shape.Rotary), rotation, shape.IndexInterleave);
            if (dim > shape.Rotary) rotated = cat([rotated, x.narrow(2, shape.Rotary, dim - shape.Rotary)], 2);
            // An orthogonal transform preserves FP32 dot products. In reduced
            // precision the rounding after the transform is part of the index.
            if (x.dtype == ScalarType.Float32) return rotated;
            var values = rotated.to_type(ScalarType.Float32);
            if (values.is_cpu() && values.is_contiguous())
            {
                Hadamard(MemoryMarshal.Cast<byte, float>(values.bytes), dim);
                return values.to_type(x.dtype);
            }
            for (int stride = 1; stride < dim; stride *= 2)
            {
                using var pass = NewDisposeScope();
                var pairs = values.reshape(-1, 2, stride);
                var a = pairs.select(1, 0);
                var b = pairs.select(1, 1);
                var next = stack([a + b, a - b], 1).view_as(values).MoveToOuterDisposeScope();
                values.Dispose();
                values = next;
            }
            return values.mul_(1 / Math.Sqrt(dim)).to_type(x.dtype);
        }
    }

    // Keep an entire row hot in L1 and reuse its storage for every butterfly.
    private static void Hadamard(Span<float> values, int width)
    {
        float factor = 1f / MathF.Sqrt(width);
        for (int start = 0; start < values.Length; start += width)
        {
            var row = values.Slice(start, width);
            for (int step = 1; step < width; step *= 2)
            for (int i = 0; i < width; i += 2 * step)
            {
                int j = i;
                if (Vector.IsHardwareAccelerated)
                {
                    for (; j <= i + step - Vector<float>.Count; j += Vector<float>.Count)
                    {
                        var a = new Vector<float>(row[j..]);
                        var b = new Vector<float>(row[(j + step)..]);
                        (a + b).CopyTo(row[j..]);
                        (a - b).CopyTo(row[(j + step)..]);
                    }
                }
                for (; j < i + step; j++)
                {
                    float a = row[j], b = row[j + step];
                    row[j] = a + b;
                    row[j + step] = a - b;
                }
            }
            for (int i = 0; i < width; ++i) row[i] *= factor;
        }
    }
}
