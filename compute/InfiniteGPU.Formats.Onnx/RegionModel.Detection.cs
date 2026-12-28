using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerDetection(GraphProto graph, NodeProto node, TensorSpec scores)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        long classes = scores.Dimensions[1];
        long selected = scores.Dimensions[0] * classes;
        string categoryCount = expr.Long(classes);
        string sequence = expr.Call("Range", [expr.Long(0), expr.Long(selected), expr.Long(1)]);
        string rows = expr.Call("Div", [sequence, categoryCount]);
        string labels = expr.Call("Mod", [sequence, categoryCount]);
        string winner = expr.Call("ArgMax", [node.Input[1]], Integer("axis", 2), Integer("keepdims", 0));
        string shape = expr.Vector(selected, 1);
        string Column(string input) => expr.Call("Reshape", [input, shape]);
        expr.Assign(node.Output[0], "Concat", [Column(rows), Column(labels), Column(winner)], Integer("axis", 1));
        graph.Node.AddRange(nodes);
    }
}
