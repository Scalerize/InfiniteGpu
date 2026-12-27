using System;
using System.Linq;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class MicroBatches
{
    // Linear exports flatten contiguous token rows, and attention exports
    // flatten [batch, heads] before batched matmuls. Keep these axes distinct
    // from ordinary samples until unpacking or a paired gradient contraction.
    private static Flow? PackedProjection(OnnxGraph graph, Flow[] flow, NodeProto op, TensorEdge output, bool training)
    {
        TensorEdge Edge(int slot) => graph[op.Input[slot]];
        Flow Input(int slot) => flow[Edge(slot).Id];
        bool FixedFrom(int slot) => op.Input.Skip(slot).All(name => name.Length == 0 || flow[graph[name].Id] == default);
        var a = Input(0);
        var left = Edge(0).Layout.Dimensions;
        var shape = output.Layout.Dimensions;

        // Dynamo emits a single integer product B * tokens or B * heads.
        // A shape value must never escape into inference arithmetic. Training
        // tracks this operation separately, since it can also scale a gradient.
        if (!training && op.OpType == "Mul" && (a.Kind is Kind.Length or Kind.PackedShape ||
            Input(1).Kind is Kind.Length or Kind.PackedShape))
        {
            int scale = a.Kind is Kind.Length or Kind.PackedShape ? 1 : 0;
            var extent = Input(1 - scale);
            if (Input(scale) != default || Edge(scale).Layout.Integers is not [> 0] ||
                extent.Position != 0 || Edge(1 - scale).Layout.Integers is not [> 0] ||
                shape.Length > 1 || output.Layout.ElementType != 7 || output.Layout.Integers is not [> 0])
                throw Unsupported();
            return Edge(scale).Layout.Integers![0] == 1 ? extent : new(Kind.PackedShape, 0);
        }
        if (op.OpType is "Reshape" or "Unsqueeze" or "Squeeze" && a.Kind == Kind.PackedShape &&
            left.Length <= 1 && shape.Length <= 1 && Edge(0).Layout.Integers is [> 0] && FixedFrom(1))
            return a;
        if (op.OpType == "Concat" && (a == new Flow(Kind.Independent, 0, 1) || a.Kind == Kind.PackedShape) &&
            Edge(0).Layout.Integers is [> 0] && left is [1] && FixedFrom(1) &&
            output.Layout.Integers is { Length: > 0 } pattern && (!training || pattern.Length >= 2))
            return new(Kind.PackedShape, 0);

        bool inferred = op.OpType == "Reshape" && Input(1) == default && Edge(1).Layout.Integers is [-1, ..];
        if (a.Position == 0 && (a.Kind == Kind.Data || !training && a.Kind == Kind.PackedRows) &&
            shape.Length >= (training ? 2 : 1) && left.Length > shape.Length &&
            (op.OpType == "Flatten" || inferred || op.OpType == "Reshape" && Input(1).Kind == Kind.PackedShape))
        {
            int after = left.Length - shape.Length + 1;
            if (shape[0] > left[0] && shape[0] == TensorLayout.Elements(left[..after]) &&
                left.AsSpan(after).SequenceEqual(shape.AsSpan(1)))
                return new(Kind.PackedRows, 0, a.BatchPower);
        }

        if (!op.Input.Any(name => name.Length > 0 && flow[graph[name].Id].Kind is Kind.PackedRows or Kind.PackedShape))
            return null;
        if (op.OpType == "Identity") return a;
        if (op.OpType is "Add" or "Sub" or "Mul" or "Div" or "Where" or "Relu" or "Gelu" or "Erf" or
            "Tanh" or "Sigmoid" or "LayerNormalization" or "Softmax" or "Cast" or "Split" ||
            !training && op.OpType is "Unsqueeze" or "Squeeze")
        {
            var row = Propagate(graph, flow, op, output, packed: true);
            return row.Kind == Kind.Data ? row with { Kind = Kind.PackedRows } : throw Unsupported();
        }
        if (a.Kind != Kind.PackedRows) throw Unsupported();
        switch (op.OpType)
        {
            // The product (rows * groups) remains the leading axis. Attention
            // can split and rejoin the hidden dimensions within each group.
            case "Reshape" when !training && a.Position == 0 && left.Length > 0 &&
                shape.Length > 0 && shape[0] == left[0] &&
                (inferred || Input(1) == new Flow(Kind.PackedShape, 0) &&
                    Edge(1).Layout.Integers is { Length: > 0 } extents && extents[0] == left[0]) &&
                TensorLayout.Elements(left[1..]) == TensorLayout.Elements(shape[1..]):
                return a;
            // Repeat-interleave lowers to [rows * n, 1] -> [rows * n, k].
            // Only inner axes can broadcast, with the original leading extent
            // proven proportional to the row count in both operands.
            case "Expand" when !training && a.Position == 0 && Input(1) == new Flow(Kind.PackedShape, 0) &&
                left.Length == shape.Length && shape.Length > 0 && left[0] == shape[0] &&
                Edge(1).Layout.Integers is { Length: > 0 } target && target.Length == shape.Length &&
                target[0] == left[0]:
                return a;
            case "Reshape" when a.Position == 0 && (Input(1) == new Flow(Kind.Length, 0) || inferred) &&
                shape.Length > left.Length:
                int after = shape.Length - left.Length + 1;
                if (left[0] != TensorLayout.Elements(shape[..after]) ||
                    !shape.AsSpan(after).SequenceEqual(left.AsSpan(1))) throw Unsupported();
                return new(Kind.Data, 0, a.BatchPower);
            case "Transpose":
                var permutation = op.Attribute.FirstOrDefault(x => x.Name == "perm")?.Ints;
                return a with { Position = permutation?.IndexOf(a.Position) ?? left.Length - 1 - a.Position };
            case "Gemm" or "MatMul" when Input(1).Kind == Kind.PackedRows:
                var b = Input(1);
                var right = Edge(1).Layout.Dimensions;
                if (op.OpType == "MatMul" && left.Length >= 3 && left.Length == right.Length &&
                    a.Position == 0 && b.Position == 0 && left[0] == right[0] &&
                    a.BatchPower + b.BatchPower is -1 or 0)
                    return a with { BatchPower = a.BatchPower + b.BatchPower };
                return AdjointProduct(graph, flow, op, output);
            case "Gemm" or "MatMul" when a.Position == 0 && FixedFrom(1) && Edge(1).Layout.Dimensions.Length == 2 &&
                !op.Attribute.Any(x => x.Name == "transA" && x.I != 0):
                if (op.Input.Count == 3 && op.Input[2].Length > 0 &&
                    (a.BatchPower != 0 || Edge(2).Layout.Dimensions is [> 1, _])) throw Unsupported();
                return a;
            case "Concat" when Axis(op.Attribute.Single(x => x.Name == "axis").I, shape.Length) != a.Position &&
                op.Input.All(name => flow[graph[name].Id] == a):
                return a;
            case "Slice" when FixedFrom(1) && op.Input.Count > 3 && op.Input[3].Length > 0 &&
                Edge(3).Layout.Integers is { } axes && axes.All(value => Axis(value, left.Length) != a.Position):
                return a;
            default: throw Unsupported();
        }
    }
}
