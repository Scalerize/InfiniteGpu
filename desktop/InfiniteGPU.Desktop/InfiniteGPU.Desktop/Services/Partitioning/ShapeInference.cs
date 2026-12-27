using System;
using System.Collections.Generic;
using System.Linq;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>
/// Resolves unannotated tensor boundaries without loading ORT or executing the supplied model.
/// Integer propagation is limited to small, statically known shape operands.
/// </summary>
internal static partial class ShapeInference
{
    internal static TensorLayout Output(NodeProto node, TensorLayout?[] inputs, int index, TensorLayout? declared)
    {
        if (node.Domain is not ("" or "ai.onnx")) return declared ?? throw Unknown(node);

        // Check the exporter's declaration against the inferred shape whenever possible.
        // Fall back to the declaration only when a shape depends on unavailable values.
        if (node.OpType == "Constant") return Constant(node);
        if (inputs.Length == 0 || !inputs[0].HasValue) return declared ?? throw Unknown(node);
        var a = Required(inputs, 0);
        var shape = a.Dimensions;
        int type = a.ElementType;
        switch (node.OpType)
        {
            case "Identity": return a;
            case "Neg" or "Not" or "Abs":
                return new(type, shape, UnaryIntegers(node.OpType, a));
            case "Ceil" or "Relu" when shape.Length == 0 && a.Reals is [double x] && double.IsFinite(x):
                return new(type, shape, Reals: [node.OpType == "Ceil" ? Math.Ceiling(x) : Math.Max(0, x)]);
            case var name when ChangesValuesOnly(name):
                return new(type, shape);
            case "Dropout": return new(index == 0 ? type : 9, shape);
            case "LayerNormalization" or "BatchNormalization" when index == 0:
                return new(type, shape);
            case "Cast": return CastShape(a, checked((int)Int(node, "to", 0)));
            case "CastLike": return CastShape(a, Required(inputs, 1).ElementType);
            case "SoftmaxCrossEntropyLoss" or "NegativeLogLikelihoodLoss":
                return ClassificationLoss(node, inputs, index);
            case "IsInf" or "IsNaN": return new(9, shape);
            case "Add" or "Sub" or "Mul" or "Div" or "Mod" or "Pow" or "And" or "Or" or "Xor"
                or "Equal" or "Greater" or "Less" or "GreaterOrEqual" or "LessOrEqual":
                var b = Required(inputs, 1);
                int resultType = node.OpType is "Equal" or "Greater" or "Less" or "GreaterOrEqual" or "LessOrEqual" ? 9 : type;
                var dimensions = Broadcast(shape, b.Dimensions);
                return new(resultType, dimensions, dimensions.Length <= 1 && type == b.ElementType
                    ? Arithmetic(node, type, a.Integers, b.Integers) : null, ScalarValue(node.OpType, a, b))
                    { Counter = IterationIndex.Shift(node.OpType, a, b) };
            case "Min" or "Max" or "Sum" or "Mean":
                var aggregate = a.Integers;
                for (int i = 1; i < inputs.Length; ++i)
                {
                    var item = Required(inputs, i);
                    shape = Broadcast(shape, item.Dimensions);
                    aggregate = shape.Length <= 1 && type == item.ElementType
                        ? Arithmetic(node, type, aggregate, item.Integers) : null;
                }
                return new(type, shape, aggregate);
            case "Where":
                var values = Required(inputs, 1);
                var other = Required(inputs, 2);
                var selected = Broadcast(shape, Broadcast(values.Dimensions, other.Dimensions));
                return new(values.ElementType, selected, selected.Length <= 1
                    ? Select(a.Integers, values.Integers, other.Integers) : null);
            case "MatMul" or "MatMulInteger":
                return new(node.OpType == "MatMulInteger" ? 6 : type, MatMul(shape, Required(inputs, 1).Dimensions));
            case "Gemm":
                var rhs = Required(inputs, 1).Dimensions;
                if (shape.Length != 2 || rhs.Length != 2) throw Invalid();
                return new(type, [shape[Int(node, "transA", 0) == 0 ? 0 : 1], rhs[Int(node, "transB", 0) == 0 ? 1 : 0]]);
            case "Transpose":
                var perm = Vector(node, "perm");
                if (perm is null) return new(type, shape.Reverse().ToArray());
                if (perm.Length != shape.Length || perm.Distinct().Count() != perm.Length) throw Invalid();
                return new(type, Array.ConvertAll(perm, i => shape[Axis(i, shape.Length)]));
            case "Shape":
                int start = Limit(Int(node, "start", 0), shape.Length);
                int end = Limit(Int(node, "end", shape.Length), shape.Length);
                return new(7, [Math.Max(0, end - start)], shape[start..Math.Max(start, end)]);
            case "Size": return new(7, [], [TensorLayout.Elements(shape)]);
            case "Gather":
                return Gather(a, Required(inputs, 1), Axis(Int(node, "axis", 0), shape.Length));
            case "GatherND":
                return GatherND(node, a, Required(inputs, 1));
            case "GatherElements":
            {
                var indices = Required(inputs, 1);
                int axis = Axis(Int(node, "axis", 0), shape.Length);
                if (indices.ElementType is not (6 or 7) || indices.Dimensions.Length != shape.Length)
                    throw Invalid();
                for (int i = 0; i < shape.Length; ++i)
                    if (i != axis && indices.Dimensions[i] > shape[i]) throw Invalid();
                return new(type, indices.Dimensions);
            }
            case "Concat":
                return Concat(inputs, Axis(Int(node, "axis", 0), shape.Length));
            case "Flatten":
                int split = Axis(Int(node, "axis", 1), shape.Length, allowEnd: true);
                return new(type, [TensorLayout.Elements(shape[..split]), TensorLayout.Elements(shape[split..])]);
            case "Reshape":
                if (Required(inputs, 1).Integers is not { } targetShape) return declared ?? throw Unknown(node);
                return new(type, Reshape(shape, targetShape, Int(node, "allowzero", 0) == 1), a.Integers);
            case "Expand":
                if (Required(inputs, 1).Integers is not { } expand) throw Unknown(node);
                var expanded = Broadcast(shape, expand);
                return new(type, expanded, BroadcastVector(a.Integers, expanded), BroadcastVector(a.Reals, expanded));
            case "ConstantOfShape":
                return ConstantShape(node, a);
            case "Range": return NumericRange(node, inputs);
            case "Tile": return Tile(node, inputs);
            case "OneHot": return OneHot(node, inputs);
            case "Pad": return Pad(node, inputs);
            case "Resize" or "Upsample": return Resize(node, inputs);
            case "Squeeze" or "Unsqueeze":
                var rawAxes = Axes(node, inputs);
                if (node.OpType == "Unsqueeze")
                {
                    if (rawAxes is null) return declared ?? throw Unknown(node);
                    int rank = checked(shape.Length + rawAxes.Length);
                    var axes = Normalize(rawAxes, rank);
                    var result = new long[rank];
                    for (int i = 0, j = 0; i < result.Length; i++) result[i] = axes.Contains(i) ? 1 : shape[j++];
                    return a with { Dimensions = result };
                }
                var squeeze = rawAxes == null ? null : Normalize(rawAxes, shape.Length);
                if (squeeze?.Any(i => shape[i] != 1) == true) throw Invalid();
                return a with { Dimensions = shape.Where((n, i) => squeeze == null ? n != 1 : !squeeze.Contains(i)).ToArray() };
            case "ReduceMean" or "ReduceSum" or "ReduceMax" or "ReduceMin" or "ReduceProd" or "ReduceL1"
                or "ReduceL2" or "ReduceLogSum" or "ReduceLogSumExp" or "ReduceSumSquare" or "ArgMax" or "ArgMin":
                bool arg = node.OpType is "ArgMax" or "ArgMin";
                long[]? reductionAxes = arg ? [Int(node, "axis", 0)] : Axes(node, inputs);
                if (reductionAxes is not { Length: > 0 } && Int(node, "noop_with_empty_axes", 0) != 0) return a;
                var reduce = reductionAxes is not { Length: > 0 } ? null : Normalize(reductionAxes, shape.Length);
                bool keep = Int(node, "keepdims", 1) != 0;
                long[] reduced = keep
                    ? shape.Select((d, i) => reduce is null || reduce.Contains(i) ? 1L : d).ToArray()
                    : shape.Where((_, i) => reduce != null && !reduce.Contains(i)).ToArray();
                return new(arg ? 7 : type, reduced);
            case "Slice":
                if (inputs.Length > 2 && (inputs[1]?.Counter != null || inputs[2]?.Counter != null))
                    return MovingSlice(node, a, inputs);
                var starts = inputs.Length > 1 ? inputs[1]?.Integers : Vector(node, "starts");
                var ends = inputs.Length > 2 ? inputs[2]?.Integers : Vector(node, "ends");
                if (starts == null || ends == null) return declared ?? throw Unknown(node);
                return Slice(a, starts, ends, inputs.Length > 3 && inputs[3] != null ?
                    inputs[3]?.Integers ?? throw Unknown(node) : Vector(node, "axes"),
                    inputs.Length > 4 && inputs[4] != null ? inputs[4]?.Integers ?? throw Unknown(node) : null);
            case "Split":
                var divided = (long[])shape.Clone();
                int at = Axis(Int(node, "axis", 0), shape.Length);
                long preceding = 0;
                var lengths = inputs.Length > 1 ? inputs[1]?.Integers : Vector(node, "split");
                if (lengths == null)
                {
                    if (inputs.Length > 1 && inputs[1] != null) return declared ?? throw Unknown(node);
                    long width = checked(shape[at] + node.Output.Count - 1) / node.Output.Count;
                    preceding = checked(width * index);
                    divided[at] = index + 1 == node.Output.Count ? shape[at] - preceding : width;
                }
                else
                {
                    if (lengths.Length != node.Output.Count || lengths.Sum() != shape[at]) throw Invalid();
                    for (int i = 0; i < index; ++i) preceding = checked(preceding + lengths[i]);
                    divided[at] = lengths[index];
                }
                if (preceding < 0 || divided[at] < 0 || preceding > shape[at] - divided[at]) throw Invalid();
                if (shape.Length == 1 && a.Integers is { } vector)
                    return new(type, divided, vector[(int)preceding..(int)(preceding + divided[at])]);
                return new(type, divided);
            case "TopK":
                long? k = inputs.Length > 1 ? inputs[1]?.Integers is [long size] ? size : null : Attribute(node, "k")?.I;
                if (k == null) return declared ?? throw Unknown(node);
                var top = (long[])shape.Clone();
                int topAxis = Axis(Int(node, "axis", -1), shape.Length);
                if (k < 0 || k > top[topAxis]) throw Invalid();
                top[topAxis] = k.Value;
                return new(index == 0 ? type : 7, top);
            case "Conv" or "AveragePool" or "MaxPool":
                return new(index == 0 ? type : 7, Spatial(node, shape, inputs));
            case "GlobalAveragePool" or "GlobalMaxPool":
                return new(type, GlobalPool(shape));
            case "DynamicQuantizeLinear":
                return index == 0 ? new(2, shape) : new(index == 1 ? 1 : 2, []);
            case "DequantizeLinear" or "QuantizeLinear":
                return new(QuantizationType(node, inputs), shape);
            default: return declared ?? throw Unknown(node);
        }
    }

    private static TensorLayout Constant(NodeProto node)
    {
        if (Attribute(node, "value")?.T is { } tensor) return OnnxWeights.Inline(tensor);
        if (Attribute(node, "value_int") is { } integer) return new(7, [], [integer.I]);
        if (Attribute(node, "value_float") is { } scalar) return new(1, [], Reals: [scalar.F]);
        if (Attribute(node, "value_ints") is { } ints)
            return new(7, [ints.Ints.Count], ints.Ints.Count <= TensorLayout.MaxRank ? ints.Ints.ToArray() : null);
        if (Attribute(node, "value_floats") is { } floats)
            return new(1, [floats.Floats.Count], Reals: floats.Floats.Count <= TensorLayout.MaxRank
                ? floats.Floats.Select(x => (double)x).ToArray() : null);
        throw Unknown(node);
    }

    // Exporters often feed the result of expanding a shape vector directly to another shape operator.
    // Evaluate only small vectors, never allocate the payload of an expanded activation.
    private static T[]? BroadcastVector<T>(T[]? source, long[] dimensions)
    {
        if (source == null || dimensions.Length > 1) return null;
        long length = dimensions.Length == 0 ? 1 : dimensions[0];
        if (length is < 0 or > TensorLayout.MaxRank) return null;
        if (length == source.Length) return source;
        return source.Length == 1 ? Enumerable.Repeat(source[0], (int)length).ToArray() : null;
    }

    private static long[] Broadcast(ReadOnlySpan<long> a, ReadOnlySpan<long> b)
    {
        var dims = new long[Math.Max(a.Length, b.Length)];
        for (int i = 1; i <= dims.Length; i++)
        {
            long l = i <= a.Length ? a[^i] : 1;
            long r = i <= b.Length ? b[^i] : 1;
            dims[^i] = l == 1 ? r : r == 1 || r == l ? l : throw Invalid();
        }
        return dims;
    }

    private static long[] MatMul(long[] a, long[] b)
    {
        if (a.Length == 0 || b.Length == 0 || a[^1] != b[b.Length == 1 ? 0 : b.Length - 2]) throw Invalid();
        var leading = Broadcast(a.AsSpan(0, Math.Max(0, a.Length - 2)), b.AsSpan(0, Math.Max(0, b.Length - 2)));
        if (a.Length > 1 && b.Length > 1) return [.. leading, a[^2], b[^1]];
        if (a.Length > 1) return [.. leading, a[^2]];
        if (b.Length > 1) return [.. leading, b[^1]];
        return [];
    }

    private static long[] Reshape(long[] shape, long[] target, bool allowZero)
    {
        long[] result = (long[])target.Clone();
        int unknown = -1;
        for (int i = 0; i < result.Length; i++)
        {
            if (result[i] == 0 && !allowZero)
                result[i] = i < shape.Length ? shape[i] : throw Invalid();
            else if (result[i] == -1)
            {
                if (unknown >= 0) throw Invalid();
                unknown = i;
                result[i] = 1;
            }
        }
        var original = TensorLayout.Elements(shape);
        var product = TensorLayout.Elements(result);
        if (unknown < 0 && product != original) throw Invalid();
        if (unknown >= 0)
        {
            if (product == 0 || original % product != 0) throw Invalid();
            result[unknown] = original / product;
        }
        return result;
    }

    private static TensorLayout Gather(TensorLayout data, TensorLayout indices, int axis)
    {
        var original = data.Dimensions;
        long[]? contents = null;
        if (axis == 0 && original.Length == 1 && data.Integers is { } source && indices.Integers is { } list)
            contents = Array.ConvertAll(list, i => source[Axis(i, source.Length)]);
        return new(data.ElementType, [.. original.AsSpan(0, axis), .. indices.Dimensions, .. original.AsSpan(axis + 1)], contents);
    }

    private static TensorLayout Concat(TensorLayout?[] inputs, int axis)
    {
        var first = Required(inputs, 0);
        var result = (long[])first.Dimensions.Clone();
        var contents = result.Length == 1 ? new List<long>() : null;
        result[axis] = 0;
        for (int i = 0; i < inputs.Length; i++)
        {
            var part = Required(inputs, i);
            var dims = part.Dimensions;
            if (dims.Length != result.Length) throw Invalid();
            for (int j = 0; j < dims.Length; j++)
                if (j != axis && dims[j] != result[j]) throw Invalid();
            result[axis] = checked(result[axis] + dims[axis]);
            if (part.Integers == null || result[axis] > TensorLayout.MaxRank) contents = null;
            else contents?.AddRange(part.Integers);
        }
        return new(first.ElementType, result, contents?.ToArray());
    }

    private static TensorLayout Slice(TensorLayout input, long[] starts, long[] ends, long[]? axes, long[]? steps)
    {
        if (starts.Length != ends.Length || (axes != null && starts.Length != axes.Length)
            || (steps != null && starts.Length != steps.Length)) throw Invalid();
        var shape = (long[])input.Dimensions.Clone();
        if (axes != null) _ = Normalize(axes, shape.Length);
        long[]? contents = input.Integers;
        double[]? reals = input.Reals;
        for (int i = 0; i < starts.Length; ++i)
        {
            int axis = Axis(axes?[i] ?? i, shape.Length);
            long size = shape[axis], step = steps?[i] ?? 1;
            if (step == 0) throw Invalid();
            long start = starts[i] < 0 ? starts[i] + size : starts[i];
            long end = ends[i] < 0 ? ends[i] + size : ends[i];
            start = Math.Clamp(start, 0, step > 0 ? size : Math.Max(0, size - 1));
            end = Math.Clamp(end, step > 0 ? 0 : -1, step > 0 ? size : size - 1);
            long interval = step > 0 ? end - start : start - end;
            long stride = step == long.MinValue ? long.MaxValue : Math.Abs(step);
            shape[axis] = size == 0 || interval <= 0 ? 0 : 1 + (interval - 1) / stride;
            contents = Take(contents);
            reals = Take(reals);

            T[]? Take<T>(T[]? prior)
            {
                if (prior == null || shape.Length != 1 || size != prior.LongLength) return null;
                var values = new T[shape[axis]];
                for (int j = 0; j < values.Length; j++) values[j] = prior[start + step * j];
                return values;
            }
        }
        return new(input.ElementType, shape, contents, reals);
    }


    private static HashSet<int> Normalize(long[] raw, int rank)
    {
        if (rank > TensorLayout.MaxRank) throw Invalid();
        var set = new HashSet<int>();
        foreach (long axis in raw)
            if (!set.Add(Axis(axis, rank))) throw Invalid();
        return set;
    }

    private static int Axis(long value, int rank, bool allowEnd = false)
    {
        if (value < 0) value += rank;
        return value < 0 || value > rank || (!allowEnd && value == rank) ? throw Invalid() : (int)value;
    }

    private static int Limit(long value, int rank) => (int)Math.Clamp(value < 0 ? value + rank : value, 0, rank);

    private static long[]? Axes(NodeProto node, TensorLayout?[] inputs) =>
        inputs.Length > 1 && inputs[1] != null ? inputs[1]?.Integers ?? throw Unknown(node) : Vector(node, "axes");

    private static TensorLayout Required(TensorLayout?[] inputs, int i) =>
        i < inputs.Length && inputs[i].HasValue ? inputs[i]!.Value : throw Invalid();

    private static long Int(NodeProto node, string key, long fallback) => Attribute(node, key)?.I ?? fallback;
    private static long[]? Vector(NodeProto node, string key) => Attribute(node, key)?.Ints.ToArray();

    private static AttributeProto? Attribute(NodeProto node, string key)
    {
        foreach (var attribute in node.Attribute)
            if (attribute.Name == key) return attribute;
        return null;
    }

    private static InvalidOperationException Invalid() => new("Invalid shape operation in the ONNX graph.");
    private static NotSupportedException Unknown(NodeProto node) =>
        new($"Unable to bound {node.OpType} output. Export with ONNX shape inference or fixed input shapes.");
}
