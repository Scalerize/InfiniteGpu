using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerSampledAxis(GraphProto graph, NodeProto node, SampledAxis axis)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string Scalar(float x) => expr.Constant(new TensorProto { DataType = 1, FloatData = { x } });
        string a = node.Input[0], b = node.Input[1], value;
        bool power = axis.Kind == OperationKind.LogSpace;
        if (axis.Steps == 1)
        {
            value = expr.Call("Unsqueeze", [a, expr.Vector(0)]);
        }
        else
        {
            string last = Scalar(axis.Steps - 1);
            string stride = expr.Call("Div", [expr.Call("Sub", [b, a]), last]);
            string i = expr.Call("Range", [Scalar(0), Scalar(axis.Steps), Scalar(1)]);
            string fromLeft = expr.Call("Add", [a, expr.Call("Mul", [stride, i])]);
            string reverse = expr.Call("Sub", [last, i]);
            string fromRight = expr.Call("Sub", [b, expr.Call("Mul", [stride, reverse])]);
            value = expr.Call("Where", [expr.Call("Less", [i, Scalar(axis.Steps / 2)]), fromLeft, fromRight]);
        }
        if (power) expr.Assign(node.Output[0], "Pow", [Scalar(axis.Base), value]);
        else expr.Assign(node.Output[0], "Identity", [value]);
        graph.Node.AddRange(nodes);
    }
}
