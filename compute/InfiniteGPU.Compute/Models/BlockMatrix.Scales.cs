namespace InfiniteGPU.Compute.Models;

public sealed partial record BlockMatrix
{
    // A block can span the row intervals of a phased reader. Its scale table
    // remains in the fixed projection data and is indexed in the original rows.
    private int RowOrigin { get; init; }
    private int ExpertRows { get; init; }

    internal int ScaleIndex(int row)
    {
        if (Packing?.Scales is not { } scales || scales.Rows == 1) return row;
        if (scales.Rows == 0) return 0;
        if (ExpertRows == 0) return checked(RowOrigin + row) / scales.Rows;
        return checked(row / ExpertRows * (1 + (ExpertRows - 1) / scales.Rows) +
            row % ExpertRows / scales.Rows);
    }

    private static BlockMatrix Scaled(TensorShape shape, GroupedPacking format, Func<string, WeightSlice> resolve,
        int rowOrigin, int sourceRows)
    {
        var grid = format.Scales ?? throw new InvalidDataException(TensorProgram.Incomplete);
        var values = Slice(shape);
        var original = shape;
        if (sourceRows != 0)
        {
            if (shape.Dimensions is not [var rows, var columns] || rowOrigin < 0 || rowOrigin > sourceRows - rows)
                throw new InvalidDataException("Invalid quantized row range.");
            if (grid.Rows != 1) original = shape with { Dimensions = [sourceRows, columns] };
        }
        else if (rowOrigin != 0) throw new InvalidDataException("Missing source dimensions.");
        var side = format.Parameters(original).ToArray();
        return new()
        {
            Values = values, Packing = format, Scales = Slice(side[0]),
            InputScale = side.Length == 2 ? Slice(side[1]) : null,
            RowOrigin = rowOrigin,
            ExpertRows = shape.Dimensions.Length == 3 ? checked((int)shape.Dimensions[1]) : 0,
            Encoding = format.Order == PackingOrder.Int8 ? BlockEncoding.Int8 : BlockEncoding.Fp8
        };

        WeightSlice Slice(TensorShape expected)
        {
            var tensor = resolve(expected.Name);
            tensor.Validate(expected);
            if (tensor.Dimensions is [var count, var height, var width])
                tensor = tensor with { Dimensions = [checked(count * height), width] };
            return tensor;
        }
    }
}
