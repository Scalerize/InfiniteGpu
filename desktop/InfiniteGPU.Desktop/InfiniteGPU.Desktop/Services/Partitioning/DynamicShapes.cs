using System;
using System.Linq;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

// Do not accept an exporter-provided output size as the bound for a shape-producing
// operation. Evaluate its small control tensors from the actual feed or the graph.
internal static partial class ShapeInference
{
    private static TensorLayout GatherND(NodeProto node, TensorLayout data, TensorLayout indices)
    {
        int batch = checked((int)Int(node, "batch_dims", 0));
        long[] source = data.Dimensions, selection = indices.Dimensions;
        if (indices.ElementType != 7 || batch < 0 || batch >= Math.Min(source.Length, selection.Length) ||
            !source.AsSpan(0, batch).SequenceEqual(selection.AsSpan(0, batch)) ||
            selection[^1] < 1 || selection[^1] > source.Length - batch) throw Invalid();
        int consumed = batch + (int)selection[^1];
        if (selection.Length - 1 + source.Length - consumed > TensorLayout.MaxRank) throw Invalid();
        return new(data.ElementType, [.. selection.AsSpan(0, selection.Length - 1), .. source.AsSpan(consumed)]);
    }

    // torch.export emits CastLike(0.0, Size(...)) as start/step operands of Range.
    // Propagate only values whose conversion is defined for the target type.
    private static TensorLayout CastShape(TensorLayout input, int target)
    {
        if (input.ElementType == target) return input;
        if (target == 9)
        {
            if (input.Integers != null)
                return new(target, input.Dimensions, Array.ConvertAll(input.Integers, static n => n == 0 ? 0L : 1L));
            if (input.Reals is { } data && data.All(static n => double.IsFinite(n) && !double.IsSubnormal(n) &&
                !float.IsSubnormal((float)n)))
                return new(target, input.Dimensions, Array.ConvertAll(data, static n => n == 0 ? 0L : 1L));
        }
        if (target is 6 or 7)
        {
            long[]? integers = input.Integers;
            if (integers == null && input.Reals is { } reals && reals.All(static n =>
                double.IsFinite(n) && n >= long.MinValue && n < 9223372036854775808d))
                integers = Array.ConvertAll(reals, static n => (long)n);
            if (target == 6 && integers != null && integers.Any(static n => n is < int.MinValue or > int.MaxValue))
                integers = null;
            return new(target, input.Dimensions, integers);
        }
        if (target is 1 or 11)
        {
            double[]? values = input.Reals;
            if (input.Integers != null)
                values = Array.ConvertAll(input.Integers, n => target == 1 ? (double)(float)n : n);
            else if (values != null && target == 1)
                values = Array.ConvertAll(values, static n => (double)(float)n);
            return new(target, input.Dimensions, Reals: values);
        }
        return new(target, input.Dimensions);
    }

    private static TensorLayout ClassificationLoss(NodeProto node, TensorLayout?[] inputs, int index)
    {
        var scores = Required(inputs, 0);
        var labels = Required(inputs, 1);
        var shape = scores.Dimensions;
        if (shape.Length < 2 || labels.ElementType is not (6 or 7) ||
            labels.Dimensions.Length != shape.Length - 1 || labels.Dimensions[0] != shape[0] ||
            !labels.Dimensions.AsSpan(1).SequenceEqual(shape.AsSpan(2)) ||
            inputs.Length > 2 && inputs[2] is { } weights &&
                (weights.Dimensions is not [long classes] || classes != shape[1]))
            throw Invalid();
        if (index == 1 && node.OpType == "SoftmaxCrossEntropyLoss") return new(scores.ElementType, shape);
        if (index != 0) throw Invalid();
        string reduction = Attribute(node, "reduction")?.S.ToStringUtf8() ?? "mean";
        return reduction switch
        {
            "mean" or "sum" => new(scores.ElementType, []),
            "none" => new(scores.ElementType, labels.Dimensions),
            _ => throw Invalid()
        };
    }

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

    private static TensorLayout NumericRange(NodeProto node, TensorLayout?[] inputs)
    {
        var a = Required(inputs, 0);
        var b = Required(inputs, 1);
        var c = Required(inputs, 2);
        if (b.ElementType != a.ElementType || c.ElementType != a.ElementType) throw Invalid();
        if (a.ElementType is 1 or 11)
        {
            if (a.Reals is not [double first] || b.Reals is not [double limit] || c.Reals is not [double delta] ||
                delta == 0 || !double.IsFinite(first) || !double.IsFinite(limit) || !double.IsFinite(delta))
                throw Unknown(node);
            double length = Math.Max(0, Math.Ceiling((limit - first) / delta));
            // Some providers compute the quotient in FP32, others promote it.
            // Only admit shapes that are independent of this choice.
            if (!double.IsFinite(length) || a.ElementType == 1 &&
                length != Math.Max(0, MathF.Ceiling(((float)limit - (float)first) / (float)delta))) throw Unknown(node);
            return new(a.ElementType, [checked((long)length)]);
        }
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
        var extent = Required(inputs, 1);
        // ONNX casts the scalar depth to int64, including a depth carried as a float.
        if (extent.Dimensions.Length > 1 || CastShape(extent, 7).Integers is not [long depth] || depth <= 0)
            throw Unknown(node);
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
        string? policy = Attribute(node, "keep_aspect_ratio_policy")?.S.ToStringUtf8();
        if (policy is not (null or "stretch" or "not_larger" or "not_smaller")) throw Unknown(node);
        var sizes = inputs.Length >= 4 ? inputs[3]?.Integers : null;
        var scales = inputs.Length >= 3 ? inputs[2]?.Reals :
            inputs.Length == 2 ? inputs[1]?.Reals : Attribute(node, "scales")?.Floats.Select(x => (double)x).ToArray();
        if (sizes is { Length: > 0 } && scales is { Length: > 0 }) throw Invalid();
        if (policy is "not_larger" or "not_smaller")
        {
            if (sizes is not { Length: > 0 } || sizes.Length != n || scales is { Length: > 0 }) throw Unknown(node);
            // The runtime derives a single float32 scale, rounding positive half sizes up.
            bool fit = policy == "not_larger";
            float ratio = fit ? float.PositiveInfinity : 0;
            for (int i = 0; i < n; ++i)
            {
                int k = axes == null ? i : Axis(axes[i], shape.Length);
                if (shape[k] <= 0 || sizes[i] <= 0) throw Invalid();
                float scale = (float)sizes[i] / shape[k];
                ratio = fit ? Math.Min(ratio, scale) : Math.Max(ratio, scale);
            }
            for (int i = 0; i < n; ++i)
            {
                int k = axes == null ? i : Axis(axes[i], shape.Length);
                shape[k] = checked((long)MathF.Round(ratio * shape[k], MidpointRounding.AwayFromZero));
            }
            return new(a.ElementType, shape);
        }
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
