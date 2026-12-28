using Google.Protobuf;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerIndexedPoolGradient(GraphProto graph, NodeProto node, IndexedPoolGradientLayout layout,
        CancellationToken token)
    {
        if (layout.Replay is { } replay)
        {
            var sample = new NodeProto { Name = node.Name + "_replay", Domain = node.Domain, Input = { node.Input[1] } };
            string port = node.Name + "_positions";
            LowerIndexedPool(graph, sample, replay, null, port, token);
            node.Input.Add(port);
        }
        LowerWindowScatter(graph, node, layout.Channels, layout.Windows, layout.Volume, layout.Output, accumulate: true);
    }

    private static void LowerWindowScatter(GraphProto graph, NodeProto node, int rows, int entries, int columns,
        TensorSpec output, bool accumulate)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string flat = expr.Vector(rows, entries);
        string samples = expr.Call("Reshape", [node.Input[0], flat]);
        string coordinates = expr.Call("Reshape", [node.Input[accumulate ? 2 : 1], flat]);
        string zeros = expr.Call("ConstantOfShape", [expr.Vector(rows, columns)]);
        string plane = expr.Call("ScatterElements", [zeros, coordinates, samples], Integer("axis", 1),
            new AttributeProto { Name = "reduction", Type = AttributeProto.Types.AttributeType.String,
                S = ByteString.CopyFromUtf8(accumulate ? "add" : "none") });
        expr.Assign(node.Output[0], "Reshape", [plane, expr.Vector(output.Dimensions.ToArray())]);
        graph.Node.AddRange(nodes);
    }
}
