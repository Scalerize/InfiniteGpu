using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // The standard RMSNormalization node has no statistics port. Retain the
    // reciprocal once when the same forward result is needed for backward.
    private static void LowerRmsStatistics(GraphProto graph, NodeProto node, Normalization op, int rank, string?[] outputs)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        int first = checked((int)(op.Axis < 0 ? op.Axis + rank : op.Axis));
        string axes = expr.Vector([.. Enumerable.Range(first, rank - first).Select(i => (long)i)]);
        string x = node.Input[0];
        string sum = expr.Call("ReduceMean", [expr.Call("Mul", [x, x]), axes], Integer("keepdims", 1));
        string eps = expr.Constant(new TensorProto { DataType = (int)ScalarType.Float32, FloatData = { op.Epsilon } });
        string denominator = expr.Call("Sqrt", [expr.Call("Add", [sum, eps])]);
        expr.Assign(outputs[1]!, "Reciprocal", [denominator]);
        if (outputs[0] is string result)
            expr.Assign(result, "Mul", [expr.Call("Mul", [x, outputs[1]!]), node.Input[1]]);
        graph.Node.AddRange(nodes);
    }

    private static void LowerLayerAdjoint(GraphProto graph, NodeProto node, LayerNormAdjoint op, int rank, string?[] outputs)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        int leading = rank - op.TrailingRank;
        string dy = node.Input[0], x = node.Input[1], mean = node.Input[2];
        string inverse = node.Input[op.Rms ? 2 : 3], weight = node.Input[op.Rms ? 3 : 4];
        string? normalized = null;
        if (outputs[0] != null || outputs[1] != null)
            normalized = expr.Call("Mul", [op.Rms ? x : expr.Call("Sub", [x, mean]), inverse]);
        if (outputs[0] is { } dx)
        {
            var axes = expr.Vector([.. Enumerable.Range(leading, op.TrailingRank).Select(i => (long)i)]);
            string weighted = expr.Call("Mul", [dy, weight]);
            string slope = CenteredSlope(expr, weighted, normalized!, axes, op.Rms);
            expr.Assign(dx, "Mul", [slope, inverse]);
        }
        if (outputs[1] is { } dw)
        {
            if (leading == 0) expr.Assign(dw, "Mul", [dy, normalized!]);
            else Sum(dw, expr.Call("Mul", [dy, normalized!]));
        }
        if (outputs[2] is { } db)
        {
            if (leading == 0) expr.Assign(db, "Identity", [dy]);
            else Sum(db, dy);
        }
        graph.Node.AddRange(nodes);

        void Sum(string output, string value) =>
            expr.Assign(output, "ReduceSum", [value, expr.Vector([.. Enumerable.Range(0, leading).Select(i => (long)i)])],
                Integer("keepdims", 0));
    }

    private static string CenteredSlope(OnnxExpression expr, string weighted, string normalized, string axes, bool rms = false)
    {
        string Average(string value) => expr.Call("ReduceMean", [value, axes], Integer("keepdims", 1));
        string dot = Average(expr.Call("Mul", [weighted, normalized]));
        string residual = rms ? weighted : expr.Call("Sub", [weighted, Average(weighted)]);
        return expr.Call("Sub", [residual, expr.Call("Mul", [normalized, dot])]);
    }
}
