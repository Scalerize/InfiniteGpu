using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

// A provider can implement dense Col2Im but reject an asymmetric or dilated
// kernel at compilation. Keep these profiles independent during placement.
internal readonly record struct PatchProbe(bool Overlap, bool Dilated, bool Padded, bool Asymmetric)
{
    internal static PatchProbe Of(ImageColumns op)
    {
        var y = op.Rows;
        var x = op.Columns;
        return new(Overlaps(y) || Overlaps(x), y.Dilation != 1 || x.Dilation != 1,
            y.Before + y.After + x.Before + x.After != 0, y.Before != y.After || x.Before != x.After);

        static bool Overlaps(PoolAxis axis) => axis.Stride <= (axis.Kernel - 1) * axis.Dilation;
    }

    internal static IEnumerable<PatchProbe> Cases()
    {
        for (int borders = 0; borders < 3; borders++)
        for (int variant = 0; variant < 4; variant++)
            yield return new((variant & 1) != 0, (variant & 2) != 0, borders > 0, borders == 2);
    }

    internal TensorRegion Build(OperationKind kind, int side)
    {
        bool fold = kind == OperationKind.Col2Im;
        int height = Asymmetric ? side - 1 : side;
        long dx = Dilated ? 2 : 1;
        var op = new ImageColumns(kind, [2, 2], [2, Overlap ? 1 : 1 + dx], [1, dx],
            Asymmetric ? [1, 0, 0, 1] : Padded ? [1, 1] : [0, 0], fold ? [height, side] : []);
        var grid = op.Grid(height, side);
        TensorSpec input = new(ScalarType.Float32,
            fold ? [1, 4, grid.Rows * grid.Columns] : [1, 1, height, side]);
        return new([input], [new(op, [0])], [1], 1 << 20);
    }

    internal static void Reference(ColumnLayout layout, ImageColumns op, ReadOnlySpan<float> input, Span<float> output)
    {
        int height = (int)layout.Image.Dimensions[^2], width = (int)layout.Image.Dimensions[^1];
        int position = 0;
        for (int y = 0; y < 2; ++y)
        for (int x = 0; x < 2; ++x)
        for (int i = 0; i < layout.Rows; ++i)
        for (int j = 0; j < layout.Columns; ++j, ++position)
        {
            long row = i * op.Rows.Stride - op.Rows.Before + y * op.Rows.Dilation;
            long col = j * op.Columns.Stride - op.Columns.Before + x * op.Columns.Dilation;
            if ((ulong)row >= (uint)height || (ulong)col >= (uint)width) continue;
            int image = (int)(row * width + col);
            if (op.Fold) output[image] += input[position];
            else output[position] = input[image];
        }
    }
}
