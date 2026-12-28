using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using global::Onnx;
using Dimension = global::Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>
/// A dynamic dimension is not by itself evidence that rows are independent. Trace the batch axis
/// and its uses as a shape value. Reject mixing rows or interpreting a sequence as a batch.
/// </summary>
internal static partial class MicroBatches
{
    internal const int Maximum = 1024;
    // Ordinals 0..batch-1 are valid for addressing the corresponding row of a
    // ScatterND. They must never escape as data (the ordinal resets in each shard).
    private enum Kind { Independent, Data, Length, RowOrdinal, ShapeOnly, RowCoordinates, Average, PackedRows, PackedShape }
    private readonly record struct Flow(Kind Kind, int Position, int BatchPower = 0);

    private static void Validate(OnnxGraph graph, IReadOnlySet<string> sliced, long rows, bool training,
        CancellationToken token)
    {
        var flow = new Flow[graph.ValueCount];
        var dependencies = Dependencies(graph);
        foreach (var name in sliced)
        {
            flow[graph[name].Id] = new(Kind.Data, 0);
            if (dependencies != null) dependencies[graph[name].Id] = true;
        }

        Trace(graph, flow, rows, training, 0, token, dependencies: dependencies);
        foreach (var output in graph.Results)
            if (flow[output.Id] != new Flow(training ? Kind.Average : Kind.Data, 0)) throw Unsupported();
        if (training && (graph.Results.Length < 2 || graph.Results[0].Layout.Dimensions.Length != 0 ||
            graph.Results.Any(output => output.Layout.ElementType != 1))) throw Unsupported();
    }

    private static void Trace(OnnxGraph graph, Flow[] flow, long rows, bool training, int depth,
        CancellationToken token, int stopReduction = -1, bool[]? dependencies = null)
    {
        bool microsoft = graph.Model.OpsetImport.Any(i => i.Domain == "com.microsoft" && i.Version == 1);
        foreach (var node in graph.Nodes)
        {
            token.ThrowIfCancellationRequested();
            var op = graph.Model.Graph.Node[node.SourceIndex];
            var kernel = RowKernel(node.Operator, microsoft, training);
            if (op.OpType.StartsWith("Random", StringComparison.Ordinal)
                || op.OpType is "Dropout" or "Bernoulli" or "Multinomial"
                    or "NonZero" or "Compress" or "Unique" or "NonMaxSuppression")
                throw Unsupported();
            bool fromRows = dependencies != null && node.Inputs.Any(input => dependencies[input.Id]);
            if (fromRows)
                foreach (var output in node.Outputs) dependencies![output.Id] = true;

            // Controls must be visited even when all explicit inputs are shared.
            // A body can read lexical captures and may contain stochastic operations.
            if (op.OpType is "Loop" or "Scan" or "If")
            {
                if (training || dependencies == null) throw Unsupported();
                if (op.OpType == "If") TraceBranches(graph, op, flow, dependencies, rows, depth, token);
                else TraceIteration(graph, op, flow, dependencies, fromRows, rows, depth, token);
                continue;
            }
            if (node.SourceIndex == stopReduction) continue;
            if (node.Inputs.All(edge => flow[edge.Id] == default)) continue;
            foreach (var result in node.Outputs)
            {
                Flow state;
                try
                {
                    state = kernel != null ? VerifyRows(kernel, graph, flow, node.Operator, op, result) :
                        PackedProjection(graph, flow, op, result, training) ??
                        (training ? Backward(graph, flow, op, result) : Propagate(graph, flow, op, result));
                }
                catch (NotSupportedException error) when (training)
                {
                    throw new NotSupportedException(
                        $"Cannot prove independent gradients at node {node.SourceIndex}. Use a single micro-batch.", error);
                }
                catch (NotSupportedException error)
                {
                    throw new NotSupportedException(
                        $"Cannot prove independent rows at node {node.SourceIndex}, depth {depth}. Use a single micro-batch.", error);
                }
                CheckAxis(result, state, rows);
                flow[result.Id] = state;
            }
        }
    }

    private static void CheckAxis(TensorEdge result, Flow state, long rows)
    {
        if (state.Kind is Kind.Independent or Kind.Length or Kind.Average or Kind.PackedShape) return;
        if ((uint)state.Position >= (uint)result.Layout.Dimensions.Length ||
            (state.Kind == Kind.PackedRows
                ? result.Layout.Dimensions[state.Position] <= 0 || result.Layout.Dimensions[state.Position] % rows != 0
                : result.Layout.Dimensions[state.Position] != rows) ||
            result.Annotation?.Type?.TensorType?.Shape?.Dim[state.Position].ValueCase == Dimension.ValueOneofCase.DimValue)
            throw Unsupported();
    }

    private static Flow Propagate(OnnxGraph graph, Flow[] flow, NodeProto op, TensorEdge output,
        bool packed = false)
    {
        TensorEdge Edge(int index) => graph[op.Input[index]];
        Flow Input(int index)
        {
            var value = flow[Edge(index).Id];
            if (!packed || value == default) return value;
            // Reuse ordinary row checks only when every varying operand is
            // identically packed. A batch-shaped residual cannot broadcast here.
            if (value is not { Kind: Kind.PackedRows, BatchPower: 0 }) throw Unsupported();
            return new(Kind.Data, value.Position);
        }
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
                    "Expand" or "Concat" or "Add" or "Max",
                Kind.ShapeOnly => op.OpType is "Identity" or "Shape" or "Add" or "Max",
                Kind.RowCoordinates => op.OpType is "ScatterND" or "GatherND",
                _ => true
            };
            if (!permitted) throw Unsupported();
        }
        switch (op.OpType)
        {
            case "Attention" or "MultiHeadAttention":
                return AttentionRows(graph, op, flow);
            case "RNN" or "GRU" or "LSTM":
            {
                // In sequence-first layout, data and recurrent states use axis 1,
                // lengths use axis 0, and the time series output uses axis 2.
                bool first = Attr("layout", 0) == 1;
                if (a != new Flow(Kind.Data, first ? 0 : 1)) throw Unsupported();
                for (int i = 1; i < op.Input.Count; i++)
                {
                    if (!Has(i)) continue;
                    Flow expected = i switch { 4 => new(Kind.Data, 0), 5 or 6 => a, _ => default };
                    if (Input(i) != expected) throw Unsupported();
                }
                return !first && rank == 4 ? new(Kind.Data, 2) : a;
            }
            case "LpNormalization":
                if (Axis(Attr("axis", -1), inRank) == d) throw Unsupported();
                break;
            case "Range":
                if (a.Kind != Kind.Independent || Input(1) != new Flow(Kind.Length, 0) ||
                    Input(2).Kind != Kind.Independent || Edge(0).Layout.Integers is not [0] ||
                    Edge(2).Layout.Integers is not [1] || output.Layout.ElementType != 7 || rank != 1)
                    throw Unsupported();
                return new(Kind.RowOrdinal, 0);
            case "STFT":
                if (a != new Flow(Kind.Data, 0)) throw Unsupported();
                break;
            case "DFT":
            {
                long axis = Has(2) ? Edge(2).Layout.Integers is [long n] ? n : throw Unsupported() :
                    Attr("axis", graph.Model.OpsetImport.Any(i => i.Domain is "" or "ai.onnx" && i.Version >= 20) ? -2 : 1);
                if (a.Kind != Kind.Data || d == Axis(axis, inRank) || d + 1 == inRank) throw Unsupported();
                break;
            }
            case "Pad":
            {
                // Filling or cropping a feature axis cannot change the row mapping.
                // A zero net pad is not enough: cropping one end and filling the
                // other could still move examples between micro-batches.
                if (a.Kind != Kind.Data || inRank != rank || !Has(1)) throw Unsupported();
                var pads = Edge(1).Layout.Integers ?? throw Unsupported();
                var axes = Has(3) ? Edge(3).Layout.Integers ?? throw Unsupported() : null;
                int count = axes?.Length ?? rank;
                if (pads.Length != count * 2) throw Unsupported();
                for (int i = 0; i < count; i++)
                    if ((axes == null ? i : Axis(axes[i], rank)) == d &&
                        (pads[i] != 0 || pads[i + count] != 0)) throw Unsupported();
                break;
            }
            case "ScatterElements":
                // Index values can only choose positions along the update axis.
                // All other coordinates, especially the batch coordinate, stay local.
                if (a.Kind != Kind.Data || Axis(Attr("axis", 0), inRank) == d ||
                    Input(1) != a || Input(2) != a ||
                    Rank(1) != inRank || Rank(2) != inRank) throw Unsupported();
                return a;
            case "ScatterND":
                // Only identity batch addressing. Other coordinates may choose an
                // element within the row but can never read or write another row.
                if (a != new Flow(Kind.Data, 0) || Input(1) != new Flow(Kind.RowCoordinates, 0) ||
                    Input(2) != a || Rank(1) != rank + 1 || Rank(2) != rank ||
                    Edge(1).Layout.Dimensions[^1] != rank ||
                    !Edge(1).Layout.Dimensions.AsSpan(0, rank).SequenceEqual(Edge(2).Layout.Dimensions))
                    throw Unsupported();
                return a;
            case "GatherElements":
            {
                var indices = Input(1);
                if (indices.Kind != Kind.Data || Rank(1) != inRank) throw Unsupported();
                int axis = Axis(Attr("axis", 0), inRank);
                // Away from the batch axis, each index must read its own row.
                // On that axis only a shared table may be indexed by a sample.
                if (axis == indices.Position ? a == default : a == indices) return indices;
                throw Unsupported();
            }
            case "GatherND":
            {
                int batch = checked((int)Attr("batch_dims", 0));
                int prefix = Rank(1) - 1;
                if (prefix < 0 || batch < 0 || batch > prefix || a.Kind != Kind.Data) throw Unsupported();
                int consumed = checked(batch + (int)Edge(1).Layout.Dimensions[^1]);
                if (consumed <= batch || consumed > inRank || rank != prefix + inRank - consumed) throw Unsupported();
                // A fixed selection from [time, batch, ...] keeps the batch
                // in the untouched suffix. It cannot itself select a row.
                if (Input(1) == default && d >= consumed) return new(Kind.Data, prefix + d - consumed);
                // Explicit batch dimensions cannot address other samples.
                if (d < batch && Input(1) == a) return a;
                // Otherwise the first index in every tuple must be the row ordinal.
                if (batch == 0 && prefix > 0 && d == 0 && Input(1) == new Flow(Kind.RowCoordinates, 0)) return a;
                throw Unsupported();
            }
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
            // The contents of a shape vector can depend on the batch length.
            // Its element count is the fixed rank, not the number of examples.
            case "Size" when a.Kind == Kind.Length:
                return default;
            case "Shape":
            {
                if (a.Kind == Kind.Length) return default;
                int Bound(long n) => (int)Math.Clamp(n < 0 ? n + inRank : n, 0L, inRank);
                int start = Bound(Attr("start", 0));
                int end = Bound(Attr("end", inRank));
                return d < start || d >= end ? default : new(Kind.Length, d - start);
            }
            case "Identity": return a;
            // CastLike reads values from its first input. The reference
            // contributes only its element type, which is fixed across rows.
            case "Cast" or "CastLike":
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
                if (a.Kind == Kind.Length && rank <= 1) return a;
                var axes = Axes(1) ?? throw Unsupported();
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
                if (a.Kind == Kind.Length && op.OpType == "Reshape" && Input(1).Kind == Kind.Independent &&
                    inRank <= 1 && rank <= 1) return a;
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
            case "MatMul" or "MatMulInteger" or "Gemm":
                return Projection(graph, flow, op, output);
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
            case "Add" or "Max" when a.Kind is Kind.RowOrdinal or Kind.ShapeOnly ||
                Has(1) && Input(1).Kind is Kind.RowOrdinal or Kind.ShapeOnly:
            {
                if (op.Input.Count != 2) throw Unsupported();
                int index = a.Kind == Kind.Independent ? 1 : 0;
                int axis = rank - Rank(index) + Input(index).Position;
                int relative = axis + Rank(1 - index) - rank;
                if (Input(1 - index).Kind != Kind.Independent ||
                    relative >= 0 && Edge(1 - index).Layout.Dimensions[relative] != 1) throw Unsupported();
                return new(Kind.ShapeOnly, axis);
            }
            case "Add" or "Sub" or "Mul" or "Div" or "Pow" or "Mod" or "Mean" or "Sum" or "Min" or "Max"
                or "BitwiseAnd" or "BitwiseOr" or "BitwiseXor" or "BitShift"
                or "Where" or "Equal" or "Less" or "LessOrEqual" or "Greater" or "GreaterOrEqual" or "And" or "Or" or "Xor":
            {
                int axis = -1;
                for (int i = 0; i < op.Input.Count; ++i)
                {
                    if (Input(i).Kind is not (Kind.Data or Kind.Independent)) throw Unsupported();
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
            case "BitwiseNot" or "BitCast":
                break;
            case "CumSum" or "CumProd":
            {
                var axis = Edge(1);
                if (axis.Producer == TensorEdge.GraphInput ||
                    axis.Producer >= 0 && !graph.Nodes[axis.Producer].IsWeightPreparation ||
                    axis.Layout.Integers is not [long dimension] || Axis(dimension, inRank) == d) throw Unsupported();
                break;
            }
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
