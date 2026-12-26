using System;
using System.Collections.Generic;
using System.Linq;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    private sealed record Operand(int Slot, int Axis, TensorProto? Tensor, List<NodeProto> Preparation, int Scale = 1);
    // A negative axis denotes a reduction over the common dimension.
    private sealed record Projection(NodeProto Node, int Width, int OutputAxis, Operand[] Parts, int NarrowTo = 0);

    private IEnumerable<Projection> Candidates(NodeProto node)
    {
        if (node.Domain is not ("" or "ai.onnx") || node.Output.Count != 1 || node.Output[0].Length == 0 ||
            node.Input.Count < 2 || node.Input[0].Length == 0 || node.Input[1].Length == 0 ||
            node.OpType is not ("MatMul" or "Gemm" or "MatMulInteger" or "Gather" or "Conv") ||
            node.Attribute.Any(a => a.T != null || a.Tensors.Count != 0)) yield break;

        var left = graph[node.Input[0]].Layout.Dimensions;
        var right = graph[node.Input[1]].Layout.Dimensions;
        var output = graph[node.Output[0]].Layout;
        if (!output.CanTransfer || output.ByteCount == 0) yield break;
        int rank = output.Dimensions.Length;
        long opset = graph.Model.OpsetImport.FirstOrDefault(x => x.Domain == node.Domain)?.Version ?? 1;
        long Attr(string name, long fallback = 0) => node.Attribute.FirstOrDefault(a => a.Name == name)?.I ?? fallback;
        bool Has(int slot) => node.Input.Count > slot && node.Input[slot].Length != 0;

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
            long groups = Attr("group", 1);
            if (groups == 1) yield return filters;
            else if (groups is > 1 and <= int.MaxValue && right[0] % groups == 0 &&
                right[1] * groups == left[1] && Resolve(0, 1) is { } channels)
            {
                // Each provider owns complete groups, including the matching input
                // channels, output filters and optional per-channel biases.
                var parts = filters.Parts.Select(p => p with { Scale = (int)(right[0] / groups) })
                    .Append(channels with { Scale = (int)right[1] }).ToArray();
                yield return new(node, (int)groups, 1, parts);
            }
            yield break;
        }

        bool gemm = node.OpType == "Gemm";
        if (node.Input.Count > (gemm ? 3 : node.OpType == "MatMul" ? 2 : 4) ||
            left.Length == 0 || right.Length == 0 || gemm && (opset < 7 ||
            Attr("transA") is not (0 or 1) || Attr("transB") is not (0 or 1))) yield break;
        int m = left.Length - (gemm && Attr("transA") == 1 ? 1 : 2);
        int n = right.Length - (gemm && Attr("transB") == 1 ? 2 : 1);
        int kLeft = left.Length - (gemm && Attr("transA") == 1 ? 2 : 1);
        int kRight = right.Length == 1 ? 0 : right.Length - (gemm && Attr("transB") == 1 ? 1 : 2);
        if (left[kLeft] != right[kRight] || left[kLeft] == 0) yield break;

        // Prefer cuts that preserve the complete dot product on each provider.
        if (right.Length >= 2 && Along(1, n, rank - 1) is { } columns) yield return columns;
        if (left.Length >= 2 && Along(0, m, rank - (right.Length == 1 ? 1 : 2)) is { } rows) yield return rows;

        // A vector projection or two very large constant operands can require slicing K.
        // Narrow floating-point outputs only after the final sum. Integer zero points
        // belong to M/N, so a K split can reuse them unmodified.
        if (opset >= (gemm ? 11 : 10) && left[kLeft] > 1 &&
            (output.ElementType is 1 or 11 or 10 or 16 || node.OpType == "MatMulInteger" && left[kLeft] > 65536) &&
            Resolve(0, kLeft) is { } a && Resolve(1, kRight) is { } b &&
            (a.Tensor != null || b.Tensor != null))
            yield return new(node, (int)left[kLeft], -1, [a, b], output.ElementType is 10 or 16 ? output.ElementType : 0);

        Projection? Along(int slot, int axis, int target)
        {
            int width = (int)output.Dimensions[target];
            if (width <= 1 || graph[node.Input[slot]].Layout.Dimensions[axis] != width ||
                Resolve(slot, axis) is not { Tensor: not null } primary) return null;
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
}
