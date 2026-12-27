using System;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>A loop counter plus a constant offset. The identity of the range distinguishes
/// nested loops, even if they happen to have the same maximum number of iterations.</summary>
internal sealed class IterationIndex
{
    private sealed record Range(long Trips);
    private readonly Range _range;
    private readonly long _offset;

    internal IterationIndex(long trips) : this(new Range(trips), 0) { }

    private IterationIndex(Range range, long offset)
    {
        _range = range;
        _offset = offset;
    }

    internal static IterationIndex? Shift(string operation, TensorLayout left, TensorLayout right)
    {
        if (operation is not ("Add" or "Sub") || left.ElementType != 7 || right.ElementType != 7) return null;
        if (operation == "Add" && left.Counter == null) (left, right) = (right, left);
        if (left.Counter is not { } index || right.Integers is not [long delta]) return null;
        long offset = checked(operation == "Sub" ? index._offset - delta : index._offset + delta);
        if (offset > long.MaxValue - Math.Max(0, index._range.Trips - 1)) return null;
        return new(index._range, offset);
    }

    internal bool TryWidth(IterationIndex end, long length, out long width)
    {
        width = 0;
        if (!ReferenceEquals(_range, end._range) || _offset < 0 || end._offset < _offset ||
            end._offset > length || end._offset + Math.Max(0, _range.Trips - 1) > length) return false;
        width = end._offset - _offset;
        return true;
    }
}

internal static partial class ShapeInference
{
    private static TensorLayout MovingSlice(NodeProto node, TensorLayout input, TensorLayout?[] inputs)
    {
        if (inputs[1] is not { Counter: { } start, Dimensions: [1] } ||
            inputs[2] is not { Counter: { } end, Dimensions: [1] } ||
            inputs.Length > 4 && inputs[4].HasValue && inputs[4]?.Integers is not [1])
            throw Unknown(node);
        var axes = inputs.Length > 3 && inputs[3].HasValue ? inputs[3]?.Integers : [0L];
        if (axes is not [long axis]) throw Unknown(node);
        int selected = Axis(axis, input.Dimensions.Length);
        if (!start.TryWidth(end, input.LowerDimensions[selected], out long length)) throw Unknown(node);
        var result = (long[])input.Dimensions.Clone();
        result[selected] = length;
        // The size is invariant. The contents, including any integers, can change on each trip.
        return new(input.ElementType, result);
    }

    // Some exporters lower a Range to scalar arithmetic, a boolean test and a Loop.
    // Respect the declared float width at each step. Non-finite and subnormal values
    // are not portable shape evidence across CPU and accelerator implementations.
    private static double[]? ScalarValue(string operation, in TensorLayout a, in TensorLayout b)
    {
        if (a.ElementType != b.ElementType || a.ElementType is not (1 or 11) ||
            a.Dimensions.Length != 0 || b.Dimensions.Length != 0 || a.Reals is not [double x] || b.Reals is not [double y])
            return null;
        if (a.ElementType == 1)
        {
            float left = (float)x, right = (float)y;
            if (!Regular(left) || !Regular(right)) return null;
            float result = operation switch
            {
                "Sub" => left - right, "Add" => left + right, "Mul" => left * right,
                "Div" when right != 0 => left / right, _ => float.NaN
            };
            return Regular(result) ? [result] : null;
        }
        if (!Regular(x) || !Regular(y)) return null;
        double value = operation switch
        {
            "Sub" => x - y, "Add" => x + y, "Mul" => x * y,
            "Div" when y != 0 => x / y, _ => double.NaN
        };
        return Regular(value) ? [value] : null;

        static bool Regular<T>(T value) where T : System.Numerics.IFloatingPointIeee754<T> =>
            T.IsFinite(value) && !T.IsSubnormal(value);
    }
}
