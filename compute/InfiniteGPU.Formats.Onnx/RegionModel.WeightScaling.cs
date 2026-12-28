using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerWeightScaling(GraphProto graph, NodeProto node, WeightScaling op, int rank, string?[] outputs)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string axes = expr.Vector([.. Enumerable.Range(0, rank).Where(i => i != op.Axis).Select(i => (long)i)]);
        string v = node.Input[op.Reverse ? 1 : 0], g = node.Input[op.Reverse ? 2 : 1];
        if (!op.Reverse)
        {
            string length = Project("ReduceL2", v, axes);
            if (outputs[0] is { } w) expr.Assign(w, "Mul", [v, expr.Call("Div", [g, length])]);
        }
        else
        {
            string dw = node.Input[0], saved = node.Input[3];
            string dot = expr.Call("ReduceSum", [expr.Call("Mul", [dw, v]), axes]);
            string dg = Project("Div", dot, saved);
            if (outputs[0] is { } dv)
            {
                string component = expr.Call("Mul", [v, expr.Call("Div", [dg, saved])]);
                expr.Assign(dv, "Mul", [expr.Call("Sub", [dw, component]), expr.Call("Div", [g, saved])]);
            }
        }
        graph.Node.AddRange(nodes);

        string Project(string operation, string x, string y)
        {
            if (outputs[1] is not { } target) return expr.Call(operation, [x, y]);
            expr.Assign(target, operation, [x, y]);
            return target;
        }
    }
}
