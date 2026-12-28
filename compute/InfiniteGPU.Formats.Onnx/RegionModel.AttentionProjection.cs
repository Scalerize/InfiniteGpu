using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerAttentionProjection(GraphProto graph, NodeProto node, TensorSpec output, string?[] destinations)
    {
        var dims = output.Dimensions;
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string shifted = expr.Call("Add", [node.Input[0], node.Input[1]]);
        string values = expr.Call("Reshape", [shifted, expr.Vector(dims[0], dims[2], 3, dims[1], dims[3])]);
        for (int port = 0; port < destinations.Length; port++)
        {
            if (destinations[port] is not { } target) continue;
            var projection = expr.Call("Gather", [values, expr.Long(port)], Integer("axis", 2));
            var order = Vector("perm", [0, 2, 1, 3]);
            if (port != 0)
            {
                expr.Assign(target, "Transpose", [projection], order);
                continue;
            }
            float factor = (float)(1 / Math.Sqrt(dims[3]));
            string scale = expr.Constant(new TensorProto { DataType = 1, FloatData = { factor } });
            expr.Assign(target, "Mul", [expr.Call("Transpose", [projection], order), scale]);
        }
        graph.Node.AddRange(nodes);
    }
}
