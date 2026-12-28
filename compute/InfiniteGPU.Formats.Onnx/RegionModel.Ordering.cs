using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerOrderStatistic(GraphProto graph, NodeProto node, OrderStatistic op,
        OrderStatisticLayout layout, string? values, string? indices)
    {
        var nodes = new List<NodeProto>();
        var names = new RegionNames(node.Name);
        var e = new OnnxExpression(node.Domain, names, nodes);
        string input = node.Input[0];
        if (layout.Permutation.Length != 0)
            input = e.Call("Transpose", [input], new AttributeProto { Name = "perm",
                Type = AttributeProto.Types.AttributeType.Ints, Ints = { layout.Permutation } });
        string matrix = e.Call("Reshape", [input, e.Vector(layout.Rows, layout.Width)]);
        if (op.Mode)
        {
            // Number of equal elements per candidate. Among maximum-frequency
            // candidates choose the smallest value, then its last original index.
            string x = e.Call("Unsqueeze", [matrix, e.Vector(2)]);
            string y = e.Call("Unsqueeze", [matrix, e.Vector(1)]);
            string matches = e.Cast(e.Call("Equal", [x, y]), (int)ScalarType.Float32);
            string counts = e.Call("ReduceSum", [matches, e.Vector(2)], Integer("keepdims", 0));
            string rowAxis = e.Vector(1);
            string peak = e.Call("ReduceMax", [counts, rowAxis]);
            string sentinel = e.Constant(new TensorProto { DataType = 1, FloatData = { float.PositiveInfinity } });
            string tied = e.Call("Where", [e.Call("Equal", [counts, peak]), matrix, sentinel]);
            string minimum = e.Call("ReduceMin", [tied, rowAxis]);
            string candidate = e.Cast(e.Call("Equal", [matrix, minimum]), (int)ScalarType.Float32);
            string last = e.Call("ArgMax", [candidate], Integer("axis", 1), Integer("select_last_index", 1));
            string shape = e.Vector(layout.Output.Dimensions.ToArray());
            if (values != null)
            {
                string value = e.Call("GatherElements", [matrix, last], Integer("axis", 1));
                e.Assign(values, "Reshape", [value, shape]);
            }
            if (indices != null) e.Assign(indices, "Reshape", [last, shape]);
            graph.Node.AddRange(nodes);
            return;
        }
        graph.Node.AddRange(nodes);
        nodes.Clear();

        // Reuse the same sorting keys as topk, with NaNs strictly higher than +infinity.
        // Gather samples from the original matrix so that signed zeros are not reconstructed.
        string sorted = names.NewNode("sorted");
        var sort = new NodeProto
        {
            Domain = node.Domain, Name = names.NewNode("rank"), OpType = "TopK",
            Input = { matrix }, Output = { sorted }
        };
        LowerSelection(graph, sort, layout.Selection, null);
        string coordinates;
        if (op.K is long k)
            coordinates = e.Call("Gather", [sorted, e.Vector(k - 1)], Integer("axis", 1));
        else
        {
            string mask = e.Cast(e.Call("IsNaN", [matrix]), 7);
            string missing = e.Call("ReduceSum", [mask, e.Vector(1)], Integer("keepdims", 1));
            string valid = e.Call("Sub", [e.Long(layout.Width), missing]);
            string zero = e.Long(0);
            string rank;
            if (op.IgnoreNaN)
            {
                string last = e.Call("Max", [zero, e.Call("Sub", [valid, e.Long(1)])]);
                rank = e.Call("Div", [last, e.Long(2)]);
            }
            else
            {
                // A NaN in the slice makes its first occurrence the ordinary median.
                string poisoned = e.Call("Greater", [missing, zero]);
                rank = e.Call("Where", [poisoned, valid, e.Long((layout.Width - 1) / 2)]);
            }
            coordinates = e.Call("GatherElements", [sorted, rank], Integer("axis", 1));
        }
        string target = e.Vector(layout.Output.Dimensions.ToArray());
        if (values != null)
        {
            string selected = e.Call("GatherElements", [matrix, coordinates], Integer("axis", 1));
            e.Assign(values, "Reshape", [selected, target]);
        }
        if (indices != null) e.Assign(indices, "Reshape", [coordinates, target]);
        graph.Node.AddRange(nodes);
    }
}
