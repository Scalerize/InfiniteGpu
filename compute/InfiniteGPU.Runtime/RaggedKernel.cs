using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.RaggedAction;

namespace InfiniteGPU.Runtime;

internal static partial class RaggedKernel
{
    internal static TensorSpec Shape(RaggedBatch op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs.Any(x => x.IsAffineQuantized)) throw Invalid();
        if (op.IsJagged) return JaggedShape(op, inputs);
        var packed = new TensorSpec(ScalarType.UInt8, [checked((op.Batch + 1 + op.Capacity) * sizeof(float))]);
        if (!op.IsSource && !inputs[op.PackedInput].Matches(packed)) throw Invalid();
        var x = inputs[0];
        switch (op.Action)
        {
            case Padded or Masked or Example:
                if (x.Type != ScalarType.Float32 || x.Dimensions is not [var batches, var rows, var width] ||
                    batches != op.Batch || width != op.Width || op.Action != Example && x.Bytes / sizeof(float) != op.Capacity)
                    throw Invalid();
                if (op.Action == Padded && !inputs[1].Matches(new(ScalarType.Int64, [op.Batch, 2])) ||
                    op.Action == Masked && !inputs[1].Matches(new(ScalarType.Bool, [op.Batch, rows]))) throw Invalid();
                return packed;
            case RaggedAction.List:
                long capacity = 0;
                foreach (var item in inputs)
                {
                    if (item.Type != ScalarType.Float32 || item.Dimensions is not [_, var columns] || columns != op.Width)
                        throw Invalid();
                    capacity += item.Bytes / sizeof(float);
                }
                if (capacity != op.Capacity) throw Invalid();
                return packed;
            case RaggedAction.Buffer:
                if (x.Type != ScalarType.Float32 || x.Dimensions is not [var length] || length != op.Capacity ||
                    !inputs[1].Matches(new(ScalarType.Int64, [op.Batch, 2])) || !inputs[1].Matches(inputs[2]) ||
                    !inputs[3].Matches(new(ScalarType.Int64, [op.Batch]))) throw Invalid();
                return packed;
            case SelectGradient:
                if (x.Type != ScalarType.Float32 || x.Dimensions is not [_, var features] || op.Width != 0 && features != op.Width)
                    throw Invalid();
                return packed;
            case SumGradient:
                if (!x.Matches(new(ScalarType.UInt8, [checked((op.Batch + 1 + op.Capacity / op.Width) * sizeof(float))])))
                    throw Invalid();
                return packed;
            case Offsets: return new(ScalarType.Int64, [op.Batch]);
            case Sizes or Strides: return new(ScalarType.Int64, [op.Batch, 2]);
            case ToPadded: return new(ScalarType.Float32, [op.Batch, op.Extent, op.Width]);
            case RaggedAction.Attention:
                if (x.Type != ScalarType.Float32 || x.Dimensions is not [var b, _, var n, var m] || b != op.Batch || n != m)
                    throw Invalid();
                return x;
            default: throw Invalid();
        }
    }

    private static InvalidDataException Invalid() => new("Invalid nested sequence shape, length or storage layout.");
}
