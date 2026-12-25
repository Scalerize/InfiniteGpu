using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Raster-order patch operators. Position interpolation uses zero padding at half-pixel
/// centres. The local attention branch never builds a full masked sequence or pads short edges.</summary>
internal static class AxialGrid
{
    internal static Tensor Positions(Tensor learned, int side, int rows, int columns)
    {
        if (rows == side && columns == side) return learned;
        using var scope = NewDisposeScope();
        int count = checked(rows * columns);
        var map = new long[count];
        var scale = new float[count];
        var positions = zeros([count, learned.size(1)], learned.dtype);
        for (int dy = 0; dy <= 1; dy++)
        for (int dx = 0; dx <= 1; dx++)
        {
            using var tap = NewDisposeScope();
            for (int i = 0; i < count; i++)
            {
                float y = (i / columns + .5f) * side / rows - .5f;
                float x = (i % columns + .5f) * side / columns - .5f;
                int iy = (int)MathF.Floor(y) + dy, ix = (int)MathF.Floor(x) + dx;
                bool inside = (uint)iy < (uint)side && (uint)ix < (uint)side;
                map[i] = inside ? checked(iy * side + ix) : 0;
                scale[i] = inside ? (1 - MathF.Abs(y - iy)) * (1 - MathF.Abs(x - ix)) : 0;
            }
            positions.add_(learned.index_select(0, tensor(map)).mul_(tensor(scale).unsqueeze(1)));
        }
        return positions.MoveToOuterDisposeScope();
    }

    internal static Tensor Attention(Tensor q, Tensor k, Tensor v, int height, int width, int side, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int count = checked(height * width);
        long heads = q.size(0), channels = q.size(2);
        if (side == 0 || height <= side && width <= side)
            return Attend(q, k, v).reshape(count, -1).MoveToOuterDisposeScope();

        var output = empty([height, width, heads, channels], q.dtype);
        for (int y = 0; y < height; y += side)
        for (int x = 0; x < width; x += side)
        {
            ct.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int rows = Math.Min(side, height - y), columns = Math.Min(side, width - x);
            Tensor Window(Tensor operand) => operand.view(heads, height, width, channels)
                .narrow(1, y, rows).narrow(2, x, columns).reshape(heads, rows * columns, channels);
            var result = Attend(Window(q), Window(k), Window(v));
            output.narrow(0, y, rows).narrow(1, x, columns).copy_(result.reshape(rows, columns, heads, channels));
        }
        return output.view(count, -1).MoveToOuterDisposeScope();

        static Tensor Attend(Tensor query, Tensor key, Tensor value) => nn.functional.scaled_dot_product_attention(
            query.unsqueeze(0), key.unsqueeze(0), value.unsqueeze(0)).transpose(1, 2);
    }
}
