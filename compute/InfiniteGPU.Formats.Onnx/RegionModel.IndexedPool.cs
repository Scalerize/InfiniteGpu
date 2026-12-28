using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerIndexedPool(GraphProto graph, NodeProto node, IndexedPoolLayout layout,
        string? values, string? indices, CancellationToken ct)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string flat = expr.Call("Reshape", [node.Input[0], expr.Vector(layout.Channels, layout.Volume)]);
        string table = expr.Constant(new TensorProto
        {
            DataType = (int)ScalarType.Int64,
            Dims = { layout.Windows, layout.Width },
            Int64Data = { layout.Coordinates(ct) }
        });
        string gathered = expr.Call("Gather", [flat, table], Integer("axis", 1));
        string? coordinates = indices == null ? null : expr.Call("Expand", [table,
            expr.Vector(layout.Channels, layout.Windows, layout.Width)]);
        SelectPoolOutputs(expr, gathered, coordinates, layout.Output, values, indices);
        graph.Node.AddRange(nodes);
    }

    private static void SelectPoolOutputs(OnnxExpression expr, string gathered, string? coordinates,
        TensorSpec output, string? values, string? indices)
    {
        string mask = expr.Cast(expr.Call("IsNaN", [gathered]), (int)ScalarType.Float32);
        var axis = Integer("axis", -1);
        string numeric = expr.Call("ArgMax", [gathered], axis);
        string last = expr.Call("ArgMax", [mask], axis, Integer("select_last_index", 1));
        string any = expr.Cast(expr.Call("ReduceMax", [mask, expr.Vector(-1)]), (int)ScalarType.Bool);
        string choice = expr.Call("Where", [any, last, numeric]);
        string shape = expr.Vector(output.Dimensions.ToArray());
        if (values != null)
        {
            var result = expr.Call("GatherElements", [gathered, choice], axis);
            expr.Assign(values, "Reshape", [result, shape]);
        }
        if (indices != null)
        {
            string selected = expr.Call("GatherElements", [coordinates!, choice], axis);
            expr.Assign(indices, "Reshape", [selected, shape]);
        }
    }
}
