using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerInsertion(GraphProto graph, NodeProto node, SortedInsertion op, InsertionLayout shape)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string sorted = expr.Call("Reshape", [node.Input[0], expr.Vector(shape.Rows, shape.Width)]);
        string matrix = expr.Vector(shape.Rows, shape.Columns);
        string queries = expr.Call("Reshape", [node.Input[1], matrix]);
        string zero = expr.Long(0), one = expr.Long(1), two = expr.Long(2);
        string lower = expr.Call("Expand", [zero, matrix]);
        string upper = expr.Call("Expand", [expr.Long(shape.Width), matrix]);
        for (int i = 0; i < shape.Rounds; ++i)
        {
            string active = expr.Call("Less", [lower, upper]);
            string mid = expr.Call("Div", [expr.Call("Add", [lower, upper]), two]);
            // A completed lookup at the end of a row has lower == upper == width.
            // Inactive lanes read a valid coordinate and retain both bounds.
            string safe = expr.Call("Where", [active, mid, zero]);
            string sample = expr.Call("GatherElements", [sorted, safe], Integer("axis", 1));
            string stop = expr.Call(op.Right ? "Greater" : "GreaterOrEqual", [sample, queries]);
            string start = expr.Call("Not", [stop]);
            upper = expr.Call("Where", [expr.Call("And", [active, stop]), safe, upper]);
            lower = expr.Call("Where", [expr.Call("And", [active, start]), expr.Call("Add", [safe, one]), lower]);
        }
        expr.Assign(node.Output[0], "Reshape", [lower, expr.Vector(shape.Output.Dimensions.ToArray())]);
        graph.Node.AddRange(nodes);
    }
}
