using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerRotary(GraphProto graph, NodeProto node, RotaryEmbedding operation, TensorSpec[] inputs)
    {
        var layout = RegionShapes.Rotation(operation, inputs);
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string data = node.Input[0];
        if (layout.Packed)
            data = expr.Call("Reshape", [data, expr.Vector(0, 0, layout.Heads, layout.Width)]);
        string cacheAxis = expr.Vector(layout.Packed ? 2 : 1);
        string cosine = Cache(node.Input[1]), sine = Cache(node.Input[2]);
        string last = expr.Vector(-1);
        string first = Slice(0, operation.Interleaved ? layout.Rotated : layout.Rotated / 2, operation.Interleaved ? 2 : 1);
        string second = Slice(operation.Interleaved ? 1 : layout.Rotated / 2, layout.Rotated, operation.Interleaved ? 2 : 1);
        var (left, right) = RotaryEmbedding.Rotate(first, second, cosine, sine,
            (a, b) => expr.Call("Mul", [a, b]), (a, b) => expr.Call("Sub", [a, b]), (a, b) => expr.Call("Add", [a, b]));
        if (operation.Interleaved)
        {
            left = expr.Call("Unsqueeze", [left, last]);
            right = expr.Call("Unsqueeze", [right, last]);
        }
        string output = expr.Call("Concat", [left, right], Integer("axis", -1));
        if (operation.Interleaved)
            output = expr.Call("Reshape", [output, expr.Vector(0, 0, 0, layout.Rotated)]);
        if (layout.Rotated < layout.Width)
            output = expr.Call("Concat", [output, Slice(layout.Rotated, layout.Width, 1)], Integer("axis", -1));
        if (layout.Packed) expr.Assign(node.Output[0], "Reshape", [output, expr.Vector(0, 0, -1)]);
        else nodes[^1].Output[0] = node.Output[0];
        graph.Node.AddRange(nodes);

        string Cache(string table)
        {
            if (operation.Indexed) table = expr.Call("Gather", [table, node.Input[3]], Integer("axis", 0));
            return expr.Call("Unsqueeze", [table, cacheAxis]);
        }

        string Slice(long start, long end, long step) =>
            expr.Call("Slice", [data, expr.Vector(start), expr.Vector(end), last, expr.Vector(step)]);
    }
}
