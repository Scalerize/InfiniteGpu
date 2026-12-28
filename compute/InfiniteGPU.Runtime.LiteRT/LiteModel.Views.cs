using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Runtime.LiteRT;

internal static partial class LiteModel
{
    private static int Reshape(LiteWriter writer, int input, TensorSpec shape, int? output = null)
    {
        int result = output ?? writer.Value(shape);
        writer.Operator(new(22, LiteOptions.Reshape, Shape: Dimensions(shape)), [input], result, null);
        return result;
    }

    private static void WritePadding(LiteWriter writer, TensorPadding pad, TensorSpec spec, int input, int output)
    {
        int rank = spec.Dimensions.Length;
        if (rank == 0 || pad.Crops || spec.Type != ScalarType.Float32 ||
            pad.Mode is not (BorderMode.Constant or BorderMode.Reflect)) throw Unsupported(pad);
        Span<int> pairs = stackalloc int[2 * rank];
        for (int i = 0; i < rank; ++i)
        {
            pairs[2 * i] = checked((int)pad.Pads[i]);
            pairs[2 * i + 1] = checked((int)pad.Pads[rank + i]);
        }
        int borders = writer.Padding(pairs);
        if (pad.Mode == BorderMode.Reflect)
            writer.Operator(new(100, LiteOptions.MirrorPad), [input, borders], output, null);
        else if (BitConverter.SingleToInt32Bits(pad.Value) == 0)
            writer.Operator(new(34, LiteOptions.Pad), [input, borders], output, null);
        else
            writer.Operator(new(60, LiteOptions.PadV2), [input, borders, writer.Scalar(pad.Value)], output, null);
    }

    private static void WriteTile(LiteWriter writer, TensorTiling tile, TensorSpec source, TensorSpec result,
        int input, int output)
    {
        if (tile.Kind == Tile)
        {
            int prefix = tile.Copies.Length - source.Dimensions.Length;
            if (prefix != 0)
                input = Reshape(writer, input, new(source.Type, [.. Enumerable.Repeat(1L, prefix), .. source.Dimensions]));
            writer.Operator(new(69, LiteOptions.Tile), [input], output, [.. tile.Copies.Select(c => checked((int)c))]);
            return;
        }
        // Collapse dimensions on either side of the repeated elements to stay within four axes.
        var shape = source.Dimensions;
        int split = tile.Axis.HasValue ? tile.Dimension(shape.Length) + 1 : shape.Length;
        long prefixElements = 1, suffixElements = 1;
        for (int i = 0; i < split; ++i) prefixElements *= shape[i];
        for (int i = split; i < shape.Length; ++i) suffixElements *= shape[i];
        int view = Reshape(writer, input, new(source.Type, [prefixElements, 1, suffixElements]));
        int expanded = writer.Value(new(source.Type, [prefixElements, tile.Copies[0], suffixElements]));
        writer.Operator(new(69, LiteOptions.Tile), [view], expanded, [1, (int)tile.Copies[0], 1]);
        Reshape(writer, expanded, result, output);
    }

    private static void WriteSoftmax(LiteWriter writer, AxisOperation op, TensorSpec source, int axis,
        int input, int output)
    {
        var kernel = op.Kind == Softmax
            ? new LiteBuiltin(25, LiteOptions.Softmax, Scalar: 1) : new LiteBuiltin(50, LiteOptions.LogSoftmax);
        var d = source.Dimensions;
        if (axis == d.Length - 1)
        {
            writer.Operator(kernel, [input], output, null);
            return;
        }
        int[] order = [.. Enumerable.Range(0, d.Length)];
        (order[^1], order[axis]) = (order[axis], order[^1]);
        var layout = new TensorSpec(source.Type, [.. order.Select(i => d[i])]);
        int moved = writer.Value(layout);
        int normalized = writer.Value(layout);
        var transpose = new LiteBuiltin(39, LiteOptions.Transpose);
        writer.Operator(transpose, [input], moved, order);
        writer.Operator(kernel, [moved], normalized, null);
        writer.Operator(transpose, [normalized], output, order);
    }

    private static void WriteMatMul(LiteWriter writer, TensorRegion region, RegionStep step, int output)
    {
        int left = step.Inputs[0], right = step.Inputs[1];
        var a = region.Values[left];
        var b = region.Values[right];
        var y = region.Values[output];
        if (a.Type != ScalarType.Float32 || b.Type != ScalarType.Float32 || y.Type != ScalarType.Float32)
            throw Unsupported(step.Operation);
        var gemm = step.Operation as Gemm;
        bool transposeLeft = gemm?.TransposeLeft == true, transposeRight = gemm?.TransposeRight == true;
        bool vectorA = a.Dimensions.Length == 1, vectorB = b.Dimensions.Length == 1;
        // The native BatchMatMul kernel may need to pack a transposed left or a row-major right input.
        if (transposeLeft) writer.Reserve(a.Bytes);
        if (!transposeRight) writer.Reserve(b.Bytes);
        var kernel = new LiteBuiltin(126, LiteOptions.BatchMatMul, Flag: transposeLeft, Right: transposeRight);
        if (vectorA || vectorB)
        {
            if (vectorA) left = Reshape(writer, left, new(a.Type, [1, a.Dimensions[0]]));
            if (vectorB) right = Reshape(writer, right, new(b.Type, [b.Dimensions[0], 1]));
            long[] shape = vectorA && vectorB ? [1, 1] : vectorA
                ? [.. y.Dimensions.AsSpan()[..^1], 1, y.Dimensions[^1]] : [.. y.Dimensions, 1];
            int matrix = writer.Value(new(y.Type, shape));
            writer.Operator(kernel, [left, right], matrix, null);
            Reshape(writer, matrix, y, output);
            return;
        }
        if (gemm is { TransposeLeft: false, TransposeRight: true, HasBias: true, Alpha: 1, Beta: 1 } &&
            region.Values[step.Inputs[2]].Dimensions is [var units] && units == b.Dimensions[0])
        {
            writer.Operator(new(9, LiteOptions.FullyConnected), step.Inputs.AsSpan(), output, null);
            return;
        }
        int product = gemm is { HasBias: true } or { Alpha: not 1 } ? writer.Value(y) : output;
        writer.Operator(kernel, [left, right], product, null);
        if (gemm is null) return;
        if (gemm.Alpha != 1)
        {
            int scaled = gemm.HasBias ? writer.Value(y) : output;
            writer.Operator(new(18, LiteOptions.Mul), [product, writer.Scalar(gemm.Alpha)], scaled, null);
            product = scaled;
        }
        if (!gemm.HasBias) return;
        int bias = step.Inputs[2];
        if (gemm.Beta != 1)
        {
            int scaled = writer.Value(region.Values[bias]);
            writer.Operator(new(18, LiteOptions.Mul), [bias, writer.Scalar(gemm.Beta)], scaled, null);
            bias = scaled;
        }
        writer.Operator(new(0, LiteOptions.Add), [product, bias], output, null);
    }
}
