using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerEmbeddingBagGradient(GraphProto graph, NodeProto node, EmbeddingBagAdjoint op,
        TensorSpec output)
    {
        var nodes = new List<NodeProto>();
        var e = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string tokens = node.Input[op.IndexPort], owners = node.Input[op.OwnerPort];
        string gradients = e.Call("Gather", [node.Input[0], owners]);
        string last = e.Vector(-1);
        if (op.PerSample)
        {
            string values = e.Call("Gather", [node.Input[1], tokens]);
            string product = e.Call("Mul", [values, gradients]);
            e.Assign(node.Output[0], "ReduceSum", [product, last], Integer("keepdims", 0));
        }
        else
        {
            string counts = e.Call("Gather", [node.Input[op.CountPort], owners]);
            string divisors = e.Call("Unsqueeze", [e.Cast(counts, 1), last]);
            string updates = e.Call("Div", [gradients, divisors]);
            string initial = e.Call("ConstantOfShape", [e.Vector(output.Dimensions.ToArray())]);
            string destinations = e.Call("Unsqueeze", [tokens, last]);
            e.Assign(node.Output[0], "ScatterND", [initial, destinations, updates],
                new AttributeProto { Name = "reduction", Type = AttributeProto.Types.AttributeType.String,
                    S = ByteString.CopyFromUtf8("add") });
        }
        graph.Node.AddRange(nodes);
    }

    private static void LowerEmbeddingBag(GraphProto graph, NodeProto node, EmbeddingBag bag,
        EmbeddingBagLayout layout, string?[] destinations)
    {
        var nodes = new List<NodeProto>();
        var e = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string weights = node.Input[0], indices = node.Input[1], offsets = node.Input[2];
        string axis = e.Long(0), last = e.Vector(-1), one = e.Long(1);
        string start = e.Vector(0), bagCount = e.Vector(layout.Bags), length = e.Vector(layout.Tokens);
        string starts = bag.IncludeLastOffset ? e.Call("Slice", [offsets, start, bagCount]) : offsets;

        // Prefix counts assign token i to the last bag whose start is <= i.
        // Repeated offsets represent empty bags. Reserve a sentinel slot after
        // the last token so trailing empty bags are valid scatter destinations.
        string startRows = e.Call("Unsqueeze", [starts, last]);
        string markers = Scatter(Fill(e.Vector(layout.Tokens + 1), 0), startRows, Fill(bagCount, 1));
        string running = e.Call("CumSum", [markers, axis]);
        string owners = e.Call("Sub", [e.Call("Slice", [running, start, length]), one]);
        string rows = e.Call("Unsqueeze", [owners, last]);
        string counts = Scatter(Fill(bagCount, 0), rows, Fill(length, 1));
        if (destinations[0] is { } pooled)
        {
            string values = e.Call("Gather", [weights, indices]);
            string initial = e.Call("ConstantOfShape", [e.Vector(layout.Bags, layout.Width)]);
            string sums = Scatter(initial, rows, values);
            string divisor = e.Call("Unsqueeze", [e.Cast(e.Call("Max", [counts, one]), 1), last]);
            e.Assign(pooled, "Div", [sums, divisor]);
        }
        if (destinations[1] is { } mapping) e.Assign(mapping, "Identity", [owners]);
        if (destinations[2] is { } sizes) e.Assign(sizes, "Identity", [counts]);
        if (destinations[3] is { } auxiliary) e.Assign(auxiliary, "Identity", [counts]);
        graph.Node.AddRange(nodes);

        string Scatter(string initial, string positions, string values) =>
            e.Call("ScatterND", [initial, positions, values],
                new AttributeProto { Name = "reduction", Type = AttributeProto.Types.AttributeType.String,
                    S = ByteString.CopyFromUtf8("add") });

        string Fill(string extent, long value) => e.Call("ConstantOfShape", [extent],
            OnnxExpression.Value(new TensorProto { DataType = (int)ScalarType.Int64,
                Dims = { 1 }, Int64Data = { value } }));
    }
}
