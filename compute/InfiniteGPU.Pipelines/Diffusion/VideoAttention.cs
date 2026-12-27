using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal static class VideoAttention
{
    internal static Tensor Grid(int frames, int height, int width, int depth)
    {
        int spatial = depth / 6, temporal = depth / 2 - 2 * spatial;
        if (depth % 2 != 0 || spatial == 0) throw new InvalidDataException("Invalid rotary width.");
        Tensor Axis(int length, int pairs, int axis)
        {
            long[] shape = [1, 1, 1, pairs];
            shape[axis] = length;
            var freq = (arange(pairs, dtype: ScalarType.Float64) * (-Math.Log(10000) / pairs)).exp();
            return (arange(length, dtype: ScalarType.Float64).unsqueeze(-1) * freq).view(shape)
                .expand(frames, height, width, pairs);
        }
        return cat([Axis(frames, temporal, 0), Axis(height, spatial, 1), Axis(width, spatial, 2)], -1)
            .reshape(1, -1, 1, depth / 2);
    }

    internal static Tensor Angles(Tensor frames, Tensor rows, Tensor columns, int[] axes, double theta)
    {
        using var scope = NewDisposeScope();
        Tensor Axis(Tensor positions, int axis)
        {
            int pairs = axes[axis] / 2;
            var rates = tensor(Enumerable.Range(0, pairs)
                .Select(i => 1f / MathF.Pow((float)theta, (float)i / pairs)).ToArray());
            long[] shape = [1, 1, 1, pairs];
            shape[axis] = positions.size(0);
            return (positions.unsqueeze(1) * rates).reshape(shape)
                .expand(frames.size(0), rows.size(0), columns.size(0), pairs);
        }
        return cat([Axis(frames, 0), Axis(rows, 1), Axis(columns, 2)], -1)
            .reshape(1, -1, 1, axes.Sum() / 2).MoveToOuterDisposeScope();
    }

    internal static void Rotate(Tensor x, Tensor cos, Tensor sin, int heads)
    {
        using var scope = NewDisposeScope();
        var pair = x.view(x.size(0), x.size(1), heads, -1, 2).unbind(-1);
        var real = pair[0].mul(cos).sub_(pair[1] * sin);
        pair[1].mul_(cos).add_(pair[0] * sin);
        pair[0].copy_(real);
    }

    internal static Tensor WithHistory(Tensor query, Tensor key, Tensor value, int heads, int tile, int prefix,
        CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int rows = Math.Min(tile, checked(2 * (int)query.size(-1) / heads));
        var history = Neural.AttentionRows(query.narrow(1, 0, prefix), key.narrow(1, 0, prefix),
            value.narrow(1, 0, prefix), heads, rows, ct);
        var current = Neural.AttentionRows(query.narrow(1, prefix, query.size(1) - prefix), key, value, heads, rows, ct);
        return cat([history, current], 1).MoveToOuterDisposeScope();
    }

    internal static Tensor Apply(Tensor query, Tensor key, Tensor value, int heads, int tile, CancellationToken ct)
    {
        int rows = Math.Min(tile, checked(2 * (int)query.size(-1) / heads));
        int length = checked((int)query.size(1));
        int group = HeadMajorAttention.BatchHeads(heads, length, rows);
        if (group == 0) return Neural.AttentionRows(query, key, value, heads, rows, ct);
        for (int i = 0; i < query.size(0); i++)
        {
            using var branch = NewDisposeScope();
            Tensor Split(Tensor x) => HeadMajorAttention.Split(x.narrow(0, i, 1), heads).contiguous();
            HeadMajorAttention.Apply(query.narrow(0, i, 1), Split(key), Split(value), length, rows, group, ct);
        }
        return query;
    }
}
