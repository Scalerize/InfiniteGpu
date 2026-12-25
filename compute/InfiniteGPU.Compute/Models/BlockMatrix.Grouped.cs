namespace InfiniteGPU.Compute.Models;

public sealed partial record BlockMatrix
{
    internal GroupedPacking? Packing { get; private init; }
    internal WeightSlice? Biases { get; private init; }

    public static BlockMatrix Grouped(TensorShape shape, IWeights weights) => Grouped(shape, weights.Resolve);

    internal static BlockMatrix Grouped(TensorShape shape, Func<string, WeightSlice> resolve,
        int rowOrigin = 0, int sourceRows = 0)
    {
        if (shape.Packing is not { Channels: false } format || shape.Dimensions.Length is not (2 or 3))
            throw new InvalidDataException("Missing packed matrix.");
        if (format.Scaled) return Scaled(shape, format, resolve, rowOrigin, sourceRows);
        var values = Slice(shape);
        var scales = Slice(format.Side(shape, "scales"));
        var biases = format.Floating ? null : Slice(format.Side(shape, "biases"));
        var encoding = format.Order switch
        {
            PackingOrder.NvFp4 => BlockEncoding.NvFp4,
            PackingOrder.MxFp4 => BlockEncoding.MxFp4,
            PackingOrder.MxFp8 => BlockEncoding.MxFp8,
            PackingOrder.RowAffine => BlockEncoding.Affine,
            _ => throw new InvalidDataException(TensorProgram.Incomplete)
        };
        var result = new BlockMatrix
        {
            Values = values, Scales = scales, Biases = biases, Packing = format, Encoding = encoding
        };
        if (result.Rows <= 0 || result.Columns <= 0 || result.Columns % format.GroupSize != 0 ||
            result.Columns * (long)format.Bits != 8L * result.RowBytes ||
            (long)result.ScaleBytes * format.GroupSize != (long)result.Columns * (format.Floating ? 1 : format.ScaleType == "F32" ? 4 : 2))
            throw new InvalidDataException("Invalid packed matrix dimensions.");
        return result;

        WeightSlice Slice(TensorShape expected)
        {
            var tensor = resolve(expected.Name);
            tensor.Validate(expected);
            if (tensor.Dimensions is [var count, var rows, var columns])
                tensor = tensor with { Dimensions = [checked(count * rows), columns] };
            return tensor;
        }
    }

    internal BlockMatrix Select(int index, int matrices)
    {
        if ((uint)index >= (uint)matrices || matrices < 1 || Rows % matrices != 0 || Packing == null)
            throw new ArgumentOutOfRangeException(nameof(index));
        if (matrices == 1) return this;
        return this with { Values = SelectRows(Values), Scales = SelectRows(Scales), Biases = Biases == null ? null : SelectRows(Biases) };

        WeightSlice SelectRows(WeightSlice tensor)
        {
            long length = tensor.Length / matrices;
            return tensor with
            {
                Dimensions = [tensor.Dimensions[0] / matrices, tensor.Dimensions[1]],
                Offset = checked(tensor.Offset + index * length), Length = length
            };
        }
    }
}
