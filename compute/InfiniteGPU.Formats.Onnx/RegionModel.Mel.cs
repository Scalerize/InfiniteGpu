using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerMel(GraphProto graph, NodeProto node, MelFilterBank bank)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string Scalar(float x) => expr.Constant(new TensorProto { DataType = 1, FloatData = { x } });
        string Row(Func<int, float> value) => expr.Constant(new TensorProto
        {
            DataType = 1, Dims = { bank.Bands }, FloatData = { Enumerable.Range(0, bank.Bands).Select(value) }
        });

        string zero = Scalar(0), one = Scalar(1);
        string bins = expr.Call("Range", [zero, Scalar(bank.Bins), one]);
        string index = expr.Call("Unsqueeze", [bins, expr.Vector(1)]);
        var edges = bank.Breakpoints();
        string center = Row(i => edges[i + 1]);
        // A collapsed arm still has a unit peak. Its nearest distinct bin is already zero.
        string left = Row(i => Math.Max(1, edges[i + 1] - edges[i]));
        string right = Row(i => Math.Max(1, edges[i + 2] - edges[i + 1]));
        string below = expr.Call("Div", [expr.Call("Sub", [center, index]), left]);
        string above = expr.Call("Div", [expr.Call("Sub", [index, center]), right]);
        string weight = expr.Call("Sub", [one, expr.Call("Max", [below, above])]);
        expr.Assign(node.Output[0], "Max", [zero, weight]);
        graph.Node.AddRange(nodes);
    }
}
