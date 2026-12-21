using System;
using System.Linq;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

// Do not accept an exporter-provided output size as the bound for a shape-producing
// operation. Evaluate its small control tensors from the actual feed or the graph.
internal static partial class ShapeInference
{
    private static TensorLayout ConstantShape(NodeProto node, TensorLayout input)
    {
        if (input.Integers is not { } dims || input.Dimensions.Length != 1) throw Unknown(node);
        var length = TensorLayout.Elements(dims);
        if (Attribute(node, "value")?.T is not { } constant) return new(1, dims);
        var fill = OnnxWeights.Inline(constant);
        if (TensorLayout.Elements(fill.Dimensions) != 1) throw Invalid();
        long[]? integers = dims.Length <= 1 && length <= TensorLayout.MaxRank && fill.Integers is [long value]
            ? Enumerable.Repeat(value, (int)length).ToArray() : null;
        return new(fill.ElementType, dims, integers);
    }

    private static TensorLayout IntegerRange(NodeProto node, TensorLayout?[] inputs)
    {
        var a = Required(inputs, 0);
        if (a.Integers is not [long start] || Required(inputs, 1).Integers is not [long end] ||
            Required(inputs, 2).Integers is not [long step] || step == 0) throw Unknown(node);
        Int128 width = step > 0 ? (Int128)end - start : (Int128)start - end;
        Int128 stride = Int128.Abs(step);
        long count = width <= 0 ? 0 : checked((long)((width + stride - 1) / stride));
        long[]? values = null;
        if (count <= TensorLayout.MaxRank)
        {
            values = new long[(int)count];
            for (int i = 0; i < count; i++) values[i] = checked((long)(start + i * (Int128)step));
        }
        return new(a.ElementType, [count], values);
    }

    private static TensorLayout Tile(NodeProto node, TensorLayout?[] inputs)
    {
        var a = Required(inputs, 0);
        var shape = (long[])a.Dimensions.Clone();
        if (Required(inputs, 1).Integers is not { } repetitions || repetitions.Length != shape.Length)
            throw Unknown(node);
        for (int i = 0; i < repetitions.Length; ++i)
        {
            if (repetitions[i] < 0) throw Invalid();
            shape[i] = checked(shape[i] * repetitions[i]);
        }
        return new(a.ElementType, shape);
    }

    private static TensorLayout OneHot(NodeProto node, TensorLayout?[] inputs)
    {
        var shape = Required(inputs, 0).Dimensions;
        if (Required(inputs, 1).Integers is not [long depth] || depth <= 0) throw Unknown(node);
        var axis = Axis(Int(node, "axis", -1), shape.Length + 1);
        return new(Required(inputs, 2).ElementType, [.. shape.AsSpan(0, axis), depth, .. shape.AsSpan(axis)]);
    }

    private static TensorLayout Pad(NodeProto node, TensorLayout?[] inputs)
    {
        var a = Required(inputs, 0);
        var shape = (long[])a.Dimensions.Clone();
        var pads = inputs.Length > 1 ? inputs[1]?.Integers : Vector(node, "pads");
        var axes = inputs.Length > 3 && inputs[3].HasValue ? inputs[3]?.Integers ?? throw Unknown(node) : null;
        int n = axes?.Length ?? shape.Length;
        if (pads is null || pads.Length != 2 * n) throw Unknown(node);
        if (axes != null) Normalize(axes, shape.Length);
        for (int i = 0; i < n; i++)
        {
            int k = axes == null ? i : Axis(axes[i], shape.Length);
            shape[k] = checked(shape[k] + pads[i] + pads[i + n]);
        }
        return new(a.ElementType, shape);
    }

    private static TensorLayout Resize(NodeProto node, TensorLayout?[] inputs)
    {
        var a = Required(inputs, 0);
        var shape = (long[])a.Dimensions.Clone();
        var axes = Vector(node, "axes");
        int n = axes?.Length ?? shape.Length;
        if (axes != null) Normalize(axes, shape.Length);
        if (Attribute(node, "keep_aspect_ratio_policy")?.S.ToStringUtf8() is not (null or "stretch"))
            throw Unknown(node);
        var sizes = inputs.Length >= 4 ? inputs[3]?.Integers : null;
        var scales = inputs.Length >= 3 ? inputs[2]?.Reals :
            inputs.Length == 2 ? inputs[1]?.Reals : Attribute(node, "scales")?.Floats.Select(x => (double)x).ToArray();
        if (sizes is { Length: > 0 } && scales is { Length: > 0 }) throw Invalid();
        for (int i = 0; i < n; ++i)
        {
            int k = axes == null ? i : Axis(axes[i], shape.Length);
            if (sizes != null && sizes.Length == n) shape[k] = sizes[i];
            else if (scales != null && scales.Length == n && scales[i] is > 0 and < double.PositiveInfinity)
                shape[k] = checked((long)Math.Floor(scales[i] * shape[k]));
            else throw Unknown(node);
        }
        return new(a.ElementType, shape);
    }
}
