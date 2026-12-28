using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerPrefix(GraphProto graph, NodeProto node, PrefixLayout scan, CumulativeExtremum op,
        string? values, string? indices, CancellationToken ct)
    {
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string current = node.Input[0];
        string? positions = null;
        if (indices != null)
        {
            long[] shape = [.. scan.Output.Dimensions];
            var vector = new TensorProto { DataType = (int)ScalarType.Int64 };
            for (int d = 0; d < shape.Length; ++d) vector.Dims.Add(d == scan.Axis ? scan.Width : 1);
            for (int i = 0; i < scan.Width; ++i) vector.Int64Data.Add(i);
            positions = expr.Call("Expand", [expr.Constant(vector), expr.Vector(shape)]);
        }

        // At step 2^k the earlier prefix overlaps the current one only near
        // the start. Ties and a NaN on both sides always select the later slot.
        for (int shift = 1; shift < scan.Width; shift *= 2)
        {
            ct.ThrowIfCancellationRequested();
            long[] lookup = new long[scan.Width];
            for (int i = shift; i < lookup.Length; ++i) lookup[i] = i - shift;
            string table = expr.Vector(lookup);
            string Previous(string input) => expr.Call("Gather", [input, table], Integer("axis", scan.Axis));
            string prior = Previous(current);
            string earlierNaN = expr.Call("And", [expr.Call("IsNaN", [prior]),
                expr.Call("Not", [expr.Call("IsNaN", [current])])]);
            string better = expr.Call(op.Minimum ? "Less" : "Greater", [prior, current]);
            string chooseEarlier = expr.Call("Or", [earlierNaN, better]);
            current = expr.Call("Where", [chooseEarlier, prior, current]);
            if (positions != null)
                positions = expr.Call("Where", [chooseEarlier, Previous(positions), positions]);
        }
        if (values != null) expr.Assign(values, "Identity", [current]);
        if (indices != null) expr.Assign(indices, "Identity", [positions!]);
        graph.Node.AddRange(nodes);
    }
}
