using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerBatchAdjoint(GraphProto graph, NodeProto node, TensorSpec input, string?[] outputs)
    {
        var nodes = new List<NodeProto>();
        var e = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        var shape = input.Dimensions;
        string dy = node.Input[0];
        string axes = e.Vector([0, .. Enumerable.Range(2, shape.Length - 2).Select(i => (long)i)]);
        if (outputs[0] != null || outputs[1] != null)
        {
            long[] dimensions = Enumerable.Repeat(1L, shape.Length).ToArray();
            dimensions[1] = shape[1];
            string affine = e.Vector(dimensions);
            string View(int port) => e.Call("Reshape", [node.Input[port], affine]);
            string inverse = View(4);
            string centered = e.Call("Sub", [node.Input[1], View(3)]);
            string normalized = e.Call("Mul", [centered, inverse]);
            if (outputs[0] is { } dx)
            {
                string weighted = e.Call("Mul", [dy, View(2)]);
                string slope = CenteredSlope(e, weighted, normalized, axes);
                e.Assign(dx, "Mul", [slope, inverse]);
            }
            if (outputs[1] is { } dw)
                e.Assign(dw, "ReduceSum", [e.Call("Mul", [dy, normalized]), axes], Integer("keepdims", 0));
        }
        if (outputs[2] is { } db) e.Assign(db, "ReduceSum", [dy, axes], Integer("keepdims", 0));
        graph.Node.AddRange(nodes);
    }

    private static void LowerGroupAdjoint(GraphProto graph, NodeProto node, GroupNormAdjoint op,
        TensorSpec input, string?[] outputs)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        var shape = input.Dimensions;
        string View(string tensor, string dims) => expr.Call("Reshape", [tensor, dims]);
        string dy = node.Input[0];
        if (outputs[0] != null || outputs[1] != null)
        {
            string groups = expr.Vector(shape[0], op.Groups, -1);
            string stats = expr.Vector(shape[0], op.Groups, 1);
            string inverse = View(node.Input[3], stats);
            string centered = expr.Call("Sub", [View(node.Input[1], groups), View(node.Input[2], stats)]);
            string normalized = expr.Call("Mul", [centered, inverse]);
            if (outputs[0] is { } dx)
            {
                var affine = Enumerable.Repeat(1L, shape.Length).ToArray();
                affine[1] = shape[1];
                string weight = View(node.Input[4], expr.Vector(affine));
                string weighted = View(expr.Call("Mul", [dy, weight]), groups);
                string slope = CenteredSlope(expr, weighted, normalized, expr.Vector(2));
                expr.Assign(dx, "Reshape", [expr.Call("Mul", [slope, inverse]), expr.Vector([.. shape])]);
            }
            if (outputs[1] is { } dw)
                Sum(dw, expr.Call("Mul", [dy, View(normalized, expr.Vector([.. shape]))]));
        }
        if (outputs[2] is { } db) Sum(db, dy);
        graph.Node.AddRange(nodes);

        void Sum(string output, string value)
        {
            long[] axes = [0, .. Enumerable.Range(2, shape.Length - 2).Select(i => (long)i)];
            expr.Assign(output, "ReduceSum", [value, expr.Vector(axes)], Integer("keepdims", 0));
        }
    }
}
