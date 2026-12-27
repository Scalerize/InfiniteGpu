using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    private sealed record Operand(int Slot, int Axis, TensorProto? Tensor, List<NodeProto> Preparation, int Scale = 1);
    // A negative axis denotes a reduction over the common dimension.
    private sealed record Projection(NodeProto Node, int Width, int OutputAxis, Operand[] Parts, int NarrowTo = 0,
        ProjectionPartition? Matrix = null)
    {
        internal string AssemblyDomain => Node.Domain == "com.microsoft" ? "" : Node.Domain;
    }

    // A cut below a non-singleton storage axis needs one HTTP range per
    // outer index. An inlined bias or a leading singleton has no such cost.
    private bool StridedRead(Projection projection) => graph.Weights.Pinned && projection.Parts.Any(part =>
        part.Tensor is { DataLocation: TensorProto.Types.DataLocation.External } external &&
        part.Axis > 0 && external.Dims.Take(part.Axis).Any(n => n > 1));

    private IEnumerable<Projection> Preferred(NodeProto node) =>
        graph.Weights.Pinned ? Candidates(node).OrderBy(StridedRead) : Candidates(node);

    private IEnumerable<Projection> Candidates(NodeProto node)
    {
        if (node.Output.Count != 1 || node.Output[0].Length == 0 ||
            node.Input.Count < 2 || node.Input[0].Length == 0 || node.Input[1].Length == 0 ||
            node.Attribute.Any(a => a.T != null || a.Tensors.Count != 0)) yield break;
        if (node.Input.Any(name => name.Length != 0 && graph[name].Layout.HasVariableSize) ||
            graph[node.Output[0]].Layout.HasVariableSize) yield break;
        if (node.Domain is not ("" or "ai.onnx"))
        {
            if (FourBitColumns(node) is { } packed) yield return packed;
            yield break;
        }

        // A registered semantic rule alone does not grant permission to rewrite a new
        // operator. This emitter also needs to implement its exact ONNX contract.
        var schema = graph.Schema(node);
        var expected = node.OpType switch
        {
            "Gather" => PartitionRule.Lookup,
            "Conv" or "QLinearConv" or "ConvInteger" => PartitionRule.Convolution,
            "MatMul" or "MatMulInteger" or "QLinearMatMul" or "Gemm" => PartitionRule.Projection,
            _ => PartitionRule.Whole
        };
        if (expected == PartitionRule.Whole || schema.Key.Domain != "" || schema.Key.Name != node.OpType ||
            schema.Effects != OperatorEffects.None || schema.Rule != expected) yield break;

        var left = graph[node.Input[0]].Layout.Dimensions;
        var right = graph[node.Input[1]].Layout.Dimensions;
        var output = graph[node.Output[0]].Layout;
        if (!output.CanTransfer || output.ByteCount == 0) yield break;
        int rank = output.Dimensions.Length;
        long opset = graph.Model.OpsetImport.FirstOrDefault(x => x.Domain == node.Domain)?.Version ?? 1;
        long Attr(string name, long fallback = 0) => node.Attribute.FirstOrDefault(a => a.Name == name)?.I ?? fallback;
        bool Has(int slot) => node.Input.Count > slot && node.Input[slot].Length != 0;

        if (node.OpType is "QLinearMatMul" or "QLinearConv" or "ConvInteger")
        {
            if (QuantizedColumns(node, schema, Resolve) is { } quantized) yield return quantized;
            yield break;
        }
        if (node.OpType == "Gather")
        {
            // Embedding columns are independent. A pinned vocabulary is stored by row,
            // so emit masked local lookups to keep each download contiguous.
            if (graph.Weights.Pinned && node.Input.Count == 2 && left.Length == 2 && left[0] > 1 &&
                opset >= 9 && Attr("axis") is 0 or -2 && graph[node.Input[1]].Layout.ElementType is 6 or 7 &&
                (output.ElementType is 1 or 6 or 7 or 10 or 11 || opset >= 13 && output.ElementType == 16) &&
                Resolve(0, 0) is { Tensor: not null } rowsOfTable)
                yield return new(node, (int)left[0], -1, [rowsOfTable]);
            if (node.Input.Count == 2 && left.Length >= 2 && (Attr("axis") == 0 || Attr("axis") == -left.Length) &&
                Along(0, left.Length - 1, rank - 1) is { } gathered) yield return gathered;
            yield break;
        }
        if (node.OpType == "Conv")
        {
            if (node.Input.Count > 3 || left.Length != right.Length || right.Length < 3 ||
                Along(1, 0, 1) is not { } filters) yield break;
            if (ConvolutionBands(filters, left, right, Resolve) is { } bands) yield return bands;
            yield break;
        }

        bool gemm = node.OpType == "Gemm";
        if (node.Input.Count > (gemm ? 3 : node.OpType == "MatMul" ? 2 : 4) ||
            left.Length == 0 || right.Length == 0 || gemm && (opset < 7 || left.Length != 2 || right.Length != 2 ||
            Attr("transA") is not (0 or 1) || Attr("transB") is not (0 or 1))) yield break;
        bool transA = gemm && Attr("transA") == 1, transB = gemm && Attr("transB") == 1;
        bool ResolveAxis(ProjectionAxis axis, out ProjectionPartition result) =>
            ProjectionPartition.TryResolve(schema, left.Length, right.Length, transA, transB, axis, out result);
        if (!ResolveAxis(ProjectionAxis.Contracted, out var common) || common.OutputRank != rank) yield break;
        int kLeft = common.InputAxis, kRight = common.WeightAxis;
        if (left[kLeft] != right[kRight] || left[kLeft] <= 0) yield break;

        // Prefer cuts that preserve the complete dot product on each provider.
        if (ResolveAxis(ProjectionAxis.Columns, out var n) &&
            Along(1, n.WeightAxis, n.OutputAxis) is { } columns) yield return columns with { Matrix = n };
        if (ResolveAxis(ProjectionAxis.Rows, out var m) &&
            Along(0, m.InputAxis, m.OutputAxis) is { } rows) yield return rows with { Matrix = m };

        // Attention and backward products can have two live operands. Slice
        // activations on each recipient and keep the full input cost in the
        // admission probe. Prefer N over K to avoid a numerical reduction.
        var a = Resolve(0, kLeft);
        var b = Resolve(1, kRight);
        bool live = node.OpType is "Gemm" or "MatMul" && a is { Tensor: null } && b is { Tensor: null };
        if (live && ResolveAxis(ProjectionAxis.Columns, out n) &&
            Along(1, n.WeightAxis, n.OutputAxis, allowLive: true) is { } activation)
            yield return activation with { Matrix = n };

        // A vector projection or two very large constant operands can require slicing K.
        // Narrow floating-point outputs only after the final sum. Integer zero points
        // belong to M/N, so a K split can reuse them unmodified.
        if (opset >= (gemm ? 11 : 10) && left[kLeft] is > 1 and <= int.MaxValue &&
            (output.ElementType is 1 or 11 or 10 or 16 || node.OpType == "MatMulInteger" && left[kLeft] > 65536) &&
            a != null && b != null && (live || a.Tensor != null || b.Tensor != null))
            yield return new(node, (int)left[kLeft], common.OutputAxis, [a, b],
                output.ElementType is 10 or 16 ? output.ElementType : 0, common);

        Projection? Along(int slot, int axis, int target, bool allowLive = false)
        {
            if (output.Dimensions[target] is < 1 or > int.MaxValue) return null;
            int width = (int)output.Dimensions[target];
            if (width <= 1 || graph[node.Input[slot]].Layout.Dimensions[axis] != width ||
                Resolve(slot, axis) is not { } primary || primary.Tensor == null && !allowLive) return null;
            int companion = node.OpType switch
            {
                "Conv" or "Gemm" => 2,
                "MatMulInteger" => 2 + slot,
                _ => -1
            };
            if (companion < 0 || !Has(companion)) return new(node, width, target, [primary]);
            var dims = graph[node.Input[companion]].Layout.Dimensions;
            int dim = dims.Length - (rank - target);
            if (node.OpType == "MatMulInteger" && dims.Length == 1) dim = 0;
            if (node.OpType == "Conv")
            {
                if (dims.Length != 1 || dims[0] != width) return null;
                dim = 0;
            }
            if (dim < 0 || dims[dim] == 1) return new(node, width, target, [primary]);
            if (dims[dim] != width || Resolve(companion, dim) is not { } other) return null;
            return new(node, width, target, [primary, other]);
        }

        Operand? Resolve(int slot, int axis)
        {
            var edge = graph[node.Input[slot]];
            if (!edge.Layout.CanTransfer || edge.Bytes == 0) return null;
            var chain = new List<NodeProto>();
            while (edge.Producer >= 0 && graph.Nodes[edge.Producer] is { IsWeightPreparation: true } op)
            {
                var preparation = graph.Model.Graph.Node[op.SourceIndex];
                if (preparation.OpType == "Constant")
                {
                    if (preparation.Attribute.FirstOrDefault(a => a.Name == "value")?.T is not { } value) return null;
                    return new(slot, axis, value, chain);
                }
                if (op.Inputs.Length != 1 || chain.Count >= 16) return null;
                if (preparation.OpType == "Transpose")
                {
                    var perm = preparation.Attribute.FirstOrDefault(a => a.Name == "perm")?.Ints;
                    int dimensions = edge.Layout.Dimensions.Length;
                    axis = perm == null ? dimensions - 1 - axis : checked((int)perm[axis]);
                    if (axis < 0) axis += dimensions;
                }
                chain.Add(preparation);
                edge = op.Inputs[0];
                if (!edge.Layout.CanTransfer) return null;
            }
            if (edge.Dense is { } tensor) return new(slot, axis, tensor, chain);
            return opset >= 10 && chain.Count == 0 && edge.Sparse == null ? new(slot, axis, null, chain) : null;
        }
    }

    // Every provider owns complete groups, including the corresponding
    // input channels, output filters and all per-channel parameters.
    private static Projection? ConvolutionBands(Projection filters, long[] left, long[] right,
        Func<int, int, Operand?> resolve)
    {
        long groups = filters.Node.Attribute.FirstOrDefault(a => a.Name == "group")?.I ?? 1;
        if (groups == 1) return right[1] == left[1] ? filters : null;
        if (groups is < 2 or > int.MaxValue || right[0] % groups != 0 ||
            left[1] is < 1 or > int.MaxValue || right[1] is < 1 or > int.MaxValue || right[1] * groups != left[1] ||
            resolve(0, 1) is not { } channels) return null;
        var parts = filters.Parts.Select(p => p with { Scale = (int)(right[0] / groups) })
            .Append(channels with { Scale = (int)right[1] }).ToArray();
        return filters with { Width = (int)groups, Parts = parts };
    }
}
