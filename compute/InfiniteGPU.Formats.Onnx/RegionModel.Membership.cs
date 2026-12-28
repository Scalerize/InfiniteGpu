using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerMembership(GraphProto graph, NodeProto node, SetMembership op, TensorSpec source)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string values = expr.Call("Reshape", [node.Input[0], expr.Vector(-1, 1)]);
        string candidates = expr.Call("Reshape", [node.Input[1], expr.Vector(-1)]);
        string matches = expr.Call("Equal", [values, candidates]);
        // Cast only the boolean flags. Large Int64 values have already been compared.
        string flags = expr.Cast(matches, (int)ScalarType.Float32);
        string maximum = expr.Call("ReduceMax", [flags, expr.Vector(1)], Integer("keepdims", 0));
        string found = expr.Cast(maximum, (int)ScalarType.Bool);
        if (op.Invert) found = expr.Call("Not", [found]);
        expr.Assign(node.Output[0], "Reshape", [found, expr.Vector(source.Dimensions.ToArray())]);
        graph.Node.AddRange(nodes);
    }
}
