using System;
using System.Collections.Generic;
using System.Linq;
using Onnx;
using Dimension = Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>
/// A dynamic dimension is not by itself evidence that rows are independent. Trace the batch axis
/// and its uses as a shape value. Reject mixing rows or interpreting a sequence as a batch.
/// </summary>
internal static class MicroBatches
{
    internal const int Maximum = 1024;
    // Ordinals 0..batch-1 are valid for addressing the corresponding row of a
    // ScatterND. They must never escape as data (the ordinal resets in each shard).
    private enum Kind { Independent, Data, Length, RowOrdinal, ShapeOnly, RowCoordinates }
    private readonly record struct Flow(Kind Kind, int Position);

    public static Dictionary<string, TensorLayout> Largest(
        ModelProto model, IReadOnlyDictionary<string, TensorLayout> feeds, int count)
    {
        if (count < 2 || count > Maximum) throw new ArgumentOutOfRangeException(nameof(count));
        var graph = model.Graph ?? throw new InvalidOperationException("Missing ONNX graph.");
        var weights = new HashSet<string>(graph.Initializer.Select(t => t.Name), StringComparer.Ordinal);
        foreach (var sparse in graph.SparseInitializer) if (sparse.Values != null) weights.Add(sparse.Values.Name);
        var scaled = new Dictionary<string, TensorLayout>(StringComparer.Ordinal);
        long samples = 0;
        string? symbol = null;
        foreach (var input in graph.Input)
        {
            if (weights.Contains(input.Name)) continue;
            var dims = input.Type?.TensorType?.Shape?.Dim;
            if (dims is not { Count: > 0 } || !feeds.TryGetValue(input.Name, out var value) ||
                value.Dimensions.Length != dims.Count || value.Dimensions[0] < count) throw Unsupported();
            var leading = dims[0].DimParam;
            if (!IsBatchName(leading) || (symbol != null && symbol != leading) ||
                (samples != 0 && value.Dimensions[0] != samples)) throw Unsupported();
            for (int i = 1; i < dims.Count; i++) if (dims[i].DimParam == leading) throw Unsupported();

            symbol = leading;
            samples = value.Dimensions[0];
            var shape = (long[])value.Dimensions.Clone();
            shape[0] = 1 + (samples - 1) / count;
            scaled.Add(input.Name, value with { Dimensions = shape, Integers = null });
        }
        if (scaled.Count == 0 || scaled.Count != feeds.Count) throw Unsupported();
        return scaled;
    }

    private static bool IsBatchName(string symbol) =>
        symbol.Contains("batch", StringComparison.OrdinalIgnoreCase) || symbol is "N" or "B";

    public static void Validate(OnnxGraph graph, long largest)
    {
        var flow = new Flow[graph.ValueCount];
        foreach (var input in graph.Model.Graph.Input)
        {
            var edge = graph[input.Name];
            if (edge.Producer == TensorEdge.GraphInput) flow[edge.Id] = new(Kind.Data, 0);
        }

        foreach (var node in graph.Nodes)
        {
            var op = graph.Model.Graph.Node[node.SourceIndex];
            bool microsoftAttention = op.Domain == "com.microsoft" && op.OpType == "MultiHeadAttention";
            if (!microsoftAttention && op.Domain is not ("" or "ai.onnx") || op.OpType.StartsWith("Random", StringComparison.Ordinal)
                || op.OpType is "Dropout" or "Bernoulli" or "Multinomial" or "If" or "Loop" or "Scan")
                throw Unsupported();

            if (node.Inputs.All(edge => flow[edge.Id].Kind == Kind.Independent)) continue;
            foreach (var result in node.Outputs)
            {
                var state = Propagate(graph, flow, op, result);
                if (state.Kind is not (Kind.Independent or Kind.Length) &&
                    ((uint)state.Position >= (uint)result.Layout.Dimensions.Length ||
                     result.Layout.Dimensions[state.Position] != largest ||
                     result.Annotation?.Type?.TensorType?.Shape?.Dim[state.Position].ValueCase == Dimension.ValueOneofCase.DimValue))
                    throw Unsupported();
                flow[result.Id] = state;
            }
        }
        foreach (var output in graph.Results)
            if (flow[output.Id] != new Flow(Kind.Data, 0)) throw Unsupported();
    }

    private static Flow Propagate(OnnxGraph graph, Flow[] flow, NodeProto op, TensorEdge output)
    {
        TensorEdge Edge(int index) => graph[op.Input[index]];
        Flow Input(int index) => flow[Edge(index).Id];
        int Rank(int index) => Edge(index).Layout.Dimensions.Length;
        bool Has(int index) => op.Input.Count > index && op.Input[index].Length > 0;
        long Attr(string name, long fallback) => op.Attribute.FirstOrDefault(a => a.Name == name)?.I ?? fallback;
        long[]? Axes(int index) => Has(index)
            ? Edge(index).Layout.Integers ?? throw Unsupported()
            : op.Attribute.FirstOrDefault(x => x.Name == "axes")?.Ints.ToArray();

        int rank = output.Layout.Dimensions.Length;
        var a = Input(0);
        int d = a.Position;
        int inRank = Rank(0);
        long[] source = Edge(0).Layout.Dimensions;
        // Keep coordinate values in a restricted subset of operations. No cast,
        // transpose, gather or arithmetic may turn an ordinal back into sample data.
        for (int i = 0; i < op.Input.Count; ++i)
        {
            if (!Has(i)) continue;
            bool permitted = Input(i).Kind switch
            {
                Kind.RowOrdinal => op.OpType is "Identity" or "Shape" or "Reshape" or "Unsqueeze" or
                    "Expand" or "Concat" or "Add",
                Kind.ShapeOnly => op.OpType is "Identity" or "Shape" or "Add",
                Kind.RowCoordinates => op.OpType is "ScatterND",
                _ => true
            };
            if (!permitted) throw Unsupported();
        }
        switch (op.OpType)
        {
            case "MultiHeadAttention" when op.Domain == "com.microsoft":
            {
                // ONNX Runtime projects each batch row independently. Key padding and attention
                // bias may share the same leading axis. Beam indirection is not a row-local operation.
                var row = new Flow(Kind.Data, 0);
                if (a != row || inRank is not (3 or 5) || rank is not (3 or 4) ||
                    Attr("num_heads", 0) <= 0 || op.Input.Count > 8) throw Unsupported();
                if (Has(1) && (Input(1) != row || Rank(1) is not (3 or 4 or 5)) ||
                    Has(2) && (Input(2) != row || Rank(2) is not (3 or 4))) throw Unsupported();
                if (Has(3) && (Input(3).Kind != Kind.Independent || Rank(3) != 1)) throw Unsupported();
                if (Has(4) && (Input(4) != row || Rank(4) is < 1 or > 3)) throw Unsupported();
                if (Has(5) && (Rank(5) != 4 || Input(5) != row &&
                    (Input(5).Kind != Kind.Independent || Edge(5).Layout.Dimensions[0] != 1))) throw Unsupported();
                for (int i = 6; i < 8; i++)
                    if (Has(i) && (Input(i) != row || Rank(i) != 4)) throw Unsupported();
                return row;
            }
            case "Range":
                if (a.Kind != Kind.Independent || Input(1) != new Flow(Kind.Length, 0) ||
                    Input(2).Kind != Kind.Independent || Edge(0).Layout.Integers is not [0] ||
                    Edge(2).Layout.Integers is not [1] || output.Layout.ElementType != 7 || rank != 1)
                    throw Unsupported();
                return new(Kind.RowOrdinal, 0);
            case "ScatterND":
                // Only identity batch addressing. Other coordinates may choose an
                // element within the row but can never read or write another row.
                if (a != new Flow(Kind.Data, 0) || Input(1) != new Flow(Kind.RowCoordinates, 0) ||
                    Input(2) != a || Rank(1) != rank + 1 || Rank(2) != rank ||
                    Edge(1).Layout.Dimensions[^1] != rank ||
                    !Edge(1).Layout.Dimensions.AsSpan(0, rank).SequenceEqual(Edge(2).Layout.Dimensions))
                    throw Unsupported();
                return a;
            case "Slice":
            {
                RequireFixed(1);
                if (Edge(1).Layout.Integers is not { } starts || Edge(2).Layout.Integers is not { } ends ||
                    starts.Length != ends.Length) throw Unsupported();
                long[]? axes = Has(3) ? Edge(3).Layout.Integers ?? throw Unsupported() : null;
                if (a.Kind == Kind.Data)
                {
                    if (axes != null && axes.Length != starts.Length) throw Unsupported();
                    for (int i = 0; i < starts.Length; ++i)
                        if (Axis(axes?[i] ?? i, inRank) == d) throw Unsupported();
                    return a;
                }
                if (a.Kind != Kind.Length || inRank != 1 || starts.Length != 1 ||
                    axes != null && (axes.Length != 1 || Axis(axes[0], inRank) != 0) ||
                    Has(4) && Edge(4).Layout.Integers is not [1]) throw Unsupported();
                long start = Math.Clamp(starts[0] < 0 ? starts[0] + source[0] : starts[0], 0, source[0]);
                return d < start || d >= start + output.Layout.Dimensions[0]
                    ? default : new(Kind.Length, checked((int)(d - start)));
            }
            case "Expand":
            {
                var target = Input(1);
                if (Rank(1) != 1 || Edge(1).Layout.Integers is not { } pattern ||
                    target.Kind is not (Kind.Length or Kind.Independent)) throw Unsupported();
                int axis = target.Kind == Kind.Length ? rank - pattern.Length + target.Position : d + rank - inRank;
                int local = axis + inRank - rank;
                if (a.Kind == Kind.Independent)
                {
                    if (target.Kind != Kind.Length || local >= 0 && source[local] != 1) throw Unsupported();
                    return new(Kind.Data, axis);
                }
                int slot = axis + pattern.Length - rank;
                if (a.Kind is not (Kind.Data or Kind.RowOrdinal) || local != d ||
                    target.Kind == Kind.Independent && slot >= 0 && pattern[slot] != 1) throw Unsupported();
                return new(a.Kind, axis);
            }
            case "Shape":
                if (a.Kind == Kind.Length) return default;
                if (Attr("start", 0) != 0 || Attr("end", inRank) != inRank) throw Unsupported();
                return new(Kind.Length, d);
            case "Identity": return a;
            case "Cast":
                if (a.Kind == Kind.Length && output.Layout.ElementType is not (6 or 7)) throw Unsupported();
                return a;
            case "Gather":
            {
                int axis = Axis(Attr("axis", 0), inRank);
                var b = Input(1);
                if (a.Kind == Kind.Length && b.Kind == Kind.Independent)
                {
                    if (axis != 0 || inRank != 1 || Edge(1).Layout.Integers is not { } indices || rank > 1)
                        throw Unsupported();
                    int slot = -1;
                    for (int i = 0; i < indices.Length; ++i)
                    {
                        if (Axis(indices[i], checked((int)source[0])) != d) continue;
                        if (slot != -1) throw Unsupported();
                        slot = i;
                    }
                    return slot < 0 ? default : new(Kind.Length, slot);
                }
                if (a.Kind == Kind.Independent && b.Kind == Kind.Data) return new(Kind.Data, axis + b.Position);
                if (a.Kind != Kind.Data || b.Kind != Kind.Independent || d == axis) throw Unsupported();
                return new(Kind.Data, d < axis ? d : d - 1 + Rank(1));
            }
            case "Squeeze" or "Unsqueeze":
            {
                RequireFixed(1);
                var axes = Axes(1) ?? throw Unsupported();
                if (a.Kind == Kind.Length && rank <= 1) return a;
                if (a.Kind is not (Kind.Data or Kind.RowOrdinal)) throw Unsupported();
                if (op.OpType == "Squeeze")
                {
                    foreach (var axis in axes) if (Axis(axis, inRank) == a.Position) throw Unsupported();
                    return new(Kind.Data, d - axes.Count(i => Axis(i, inRank) < a.Position));
                }
                foreach (var axis in axes.Select(i => Axis(i, rank)).Order())
                    if (axis <= d) d++;
                return new(a.Kind, d);
            }
            case "Concat":
            {
                int axis = Axis(Attr("axis", 0), rank);
                if (a.Kind == Kind.RowOrdinal)
                {
                    if (d != 0 || rank < 2 || axis != rank - 1 || source[^1] != 1) throw Unsupported();
                    for (int i = 1; i < op.Input.Count; ++i)
                        if (Input(i) != new Flow(Kind.Data, 0)) throw Unsupported();
                    return new(Kind.RowCoordinates, 0);
                }
                if (a.Kind == Kind.Data)
                {
                    for (int i = 1; i < op.Input.Count; i++) if (Input(i) != a) throw Unsupported();
                    if (d == axis) throw Unsupported();
                    return a;
                }
                if (rank != 1) throw Unsupported();
                int offset = 0;
                int marker = -1;
                for (int i = 0; i < op.Input.Count; ++i)
                {
                    var item = Input(i);
                    if (item.Kind is not (Kind.Length or Kind.Independent) ||
                        (item.Kind == Kind.Length && marker >= 0)) throw Unsupported();
                    if (item.Kind == Kind.Length) marker = offset + item.Position;
                    offset = checked(offset + (int)Edge(i).Layout.Dimensions[0]);
                }
                return marker < 0 ? default : new(Kind.Length, marker);
            }
            case "ConstantOfShape":
                if (a.Kind != Kind.Length) throw Unsupported();
                return new(Kind.Data, d);
            case "Reshape" or "Flatten":
            {
                if (a.Kind is not (Kind.Data or Kind.RowOrdinal)) throw Unsupported();
                int target;
                if (op.OpType == "Flatten")
                {
                    long axis = Attr("axis", 1);
                    target = d < (axis < 0 ? axis + inRank : axis) ? 0 : 1;
                }
                else
                {
                    var b = Input(1);
                    if (b.Kind is not (Kind.Length or Kind.Independent) ||
                        Edge(1).Layout.Integers is not { } pattern) throw Unsupported();
                    target = b.Kind == Kind.Length ? b.Position : -1;
                    if (Attr("allowzero", 0) == 0 && d < pattern.Length && pattern[d] == 0)
                    {
                        if (target >= 0) throw Unsupported();
                        target = d;
                    }
                    if (target == -1) target = Array.IndexOf(pattern, -1L);
                }
                if (target < 0 || target >= rank || TensorLayout.Elements(source[..d]) !=
                    TensorLayout.Elements(output.Layout.Dimensions[..target]) ||
                    TensorLayout.Elements(source[(d + 1)..]) != TensorLayout.Elements(output.Layout.Dimensions[(target + 1)..]))
                    throw Unsupported();
                return new(a.Kind, target);
            }
            case "Transpose":
            {
                if (a.Kind != Kind.Data) throw Unsupported();
                var perm = op.Attribute.FirstOrDefault(x => x.Name == "perm")?.Ints;
                return new(Kind.Data, perm == null ? rank - 1 - d : perm.IndexOf(d));
            }
            case "MatMul" or "MatMulInteger":
            {
                RequireFixed(2);
                int axis = -1;
                for (int i = 0; i < 2; i++)
                {
                    var item = Input(i);
                    if (item.Kind == Kind.Independent) continue;
                    if (item.Kind != Kind.Data || Rank(i) < 2 || Rank(1-i) < 2 ||
                        item.Position == Rank(i) - (i == 0 ? 1 : 2)) throw Unsupported();
                    int at = item.Position < Rank(i) - 2 ? rank - Rank(i) + item.Position : rank - (i == 0 ? 2 : 1);
                    if (axis != -1 && axis != at) throw Unsupported();
                    axis = at;
                }
                if (axis < 0) throw Unsupported();
                if (axis < rank - 2) ValidateBroadcast(axis, 2);
                return new(Kind.Data, axis);
            }
            case "Gemm":
                RequireFixed(1);
                if (a.Kind != Kind.Data || d != (Attr("transA", 0) == 0 ? 0 : 1)) throw Unsupported();
                if (Has(2) && Rank(2) == 2 && Edge(2).Layout.Dimensions[0] != 1) throw Unsupported();
                return new(Kind.Data, 0);
            case "Equal" when a.Kind == Kind.Length || Input(1).Kind == Kind.Length:
            {
                // Exporters use Where(Equal(shape,-1), ones, shape) to normalize an
                // Expand pattern. A non-empty batch is never a non-positive sentinel.
                int fixedIndex = a.Kind == Kind.Length ? 1 : 0;
                if (Input(fixedIndex).Kind != Kind.Independent ||
                    Edge(fixedIndex).Layout.Integers is not { } check || check.Any(n => n > 0) ||
                    output.Layout.Integers == null) throw Unsupported();
                return default;
            }
            case "Where" when Input(1).Kind == Kind.Length || Input(2).Kind == Kind.Length:
            {
                int dynamicIndex = Input(1).Kind == Kind.Length ? 1 : 2;
                int slot = Input(dynamicIndex).Position;
                if (a.Kind != Kind.Independent || Input(3 - dynamicIndex).Kind != Kind.Independent ||
                    rank != 1 || Rank(dynamicIndex) != 1 || output.Layout.Integers is not { } selected ||
                    selected.Length != Edge(dynamicIndex).Layout.Dimensions[0] ||
                    Edge(0).Layout.Integers is not { Length: > 0 } mask ||
                    (mask[mask.Length == 1 ? 0 : slot] != 0) != (dynamicIndex == 1)) throw Unsupported();
                return new(Kind.Length, slot);
            }
            case "Add" when a.Kind is Kind.RowOrdinal or Kind.ShapeOnly || Input(1).Kind is Kind.RowOrdinal or Kind.ShapeOnly:
            {
                int index = a.Kind == Kind.Independent ? 1 : 0;
                int axis = rank - Rank(index) + Input(index).Position;
                int relative = axis + Rank(1 - index) - rank;
                if (Input(1 - index).Kind != Kind.Independent ||
                    relative >= 0 && Edge(1 - index).Layout.Dimensions[relative] != 1) throw Unsupported();
                return new(Kind.ShapeOnly, axis);
            }
            case "Add" or "Sub" or "Mul" or "Div" or "Pow" or "Mod" or "Mean" or "Sum" or "Min" or "Max"
                or "Where" or "Equal" or "Less" or "LessOrEqual" or "Greater" or "GreaterOrEqual" or "And" or "Or" or "Xor":
            {
                int axis = -1;
                for (int i = 0; i < op.Input.Count; ++i)
                {
                    if (Input(i).Kind == Kind.Length) throw Unsupported();
                    if (Input(i).Kind == Kind.Data) axis = rank - Rank(i) + Input(i).Position;
                }
                if (axis < 0) throw Unsupported();
                ValidateBroadcast(axis, op.Input.Count);
                return new(Kind.Data, axis);
            }
            case "ReduceMean" or "ReduceSum" or "ReduceMax" or "ReduceMin" or "ReduceProd" or "ReduceL1"
                or "ReduceL2" or "ReduceLogSum" or "ReduceLogSumExp" or "ReduceSumSquare" or "ArgMax" or "ArgMin":
            {
                RequireFixed(1);
                long[] axes = op.OpType is "ArgMax" or "ArgMin" ? [Attr("axis", 0)] : Axes(1) ?? throw Unsupported();
                if (axes.Length == 0 || axes.Any(i => Axis(i, inRank) == a.Position)) throw Unsupported();
                if (Attr("keepdims", 1) == 0) d -= axes.Count(i => Axis(i, inRank) < a.Position);
                if (a.Kind != Kind.Data) throw Unsupported();
                return new(Kind.Data, d);
            }
            case "Softmax" or "LogSoftmax" or "LayerNormalization":
            {
                long opset = graph.Model.OpsetImport.FirstOrDefault(x => x.Domain == op.Domain)?.Version ?? 1;
                int axis = Axis(Attr("axis", op.OpType == "LayerNormalization" || opset >= 13 ? -1 : 1), inRank);
                if (op.OpType == "LayerNormalization" || opset < 13)
                {
                    if (axis <= d) throw Unsupported();
                }
                else if (axis == d) throw Unsupported();
                break;
            }
            case "Split" or "TopK":
                if (Axis(Attr("axis", op.OpType == "Split" ? 0 : -1), inRank) == d) throw Unsupported();
                break;
            case "Conv" or "AveragePool" or "MaxPool" or "GlobalAveragePool" or "GlobalMaxPool"
                or "InstanceNormalization" or "BatchNormalization" or "LRN":
                if (d != 0 || op.Output.Count != 1 || Attr("training_mode", 0) != 0) throw Unsupported();
                break;
            case "Abs" or "Acos" or "Acosh" or "Asin" or "Asinh" or "Atan" or "Atanh" or "Ceil"
                or "Cos" or "Cosh" or "Exp" or "Floor" or "Log" or "Neg" or "Reciprocal" or "Round"
                or "Sign" or "Sin" or "Sinh" or "Sqrt" or "Tan" or "Tanh" or "Relu" or "Gelu" or "Erf"
                or "LeakyRelu" or "Elu" or "Selu" or "Sigmoid" or "HardSigmoid" or "HardSwish" or "Softplus"
                or "Softsign" or "Clip" or "Not" or "IsInf" or "IsNaN":
                break;
            default:
                throw Unsupported();
        }
        RequireFixed(1);
        return a.Kind == Kind.Data ? a : throw Unsupported();

        void RequireFixed(int first)
        {
            for (int i = first; i < op.Input.Count; ++i)
                if (Has(i) && Input(i).Kind != Kind.Independent) throw Unsupported();
        }

        void ValidateBroadcast(int axis, int count)
        {
            for (int i = 0; i < count; ++i)
            {
                int local = axis - rank + Rank(i);
                if (Input(i).Kind == Kind.Data)
                {
                    if (Input(i).Position != local) throw Unsupported();
                }
                else if (local >= 0 && Edge(i).Layout.Dimensions[local] != 1) throw Unsupported();
            }
        }
    }

    private static int Axis(long value, int rank)
    {
        if (value < 0) value += rank;
        return value >= 0 && value < rank ? (int)value : throw Unsupported();
    }

    private static NotSupportedException Unsupported() => new(
        "Independent samples on a dynamic leading batch axis could not be verified. Use a single micro-batch.");
}
