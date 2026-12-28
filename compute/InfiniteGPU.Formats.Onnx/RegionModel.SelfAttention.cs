using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerSelfAttention(GraphProto graph, NodeProto node, ProjectedSelfAttention op,
        SelfAttentionLayout layout, string? probabilities)
    {
        var names = new RegionNames(node.Name);
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, names, nodes);
        string Matrix(string x, string w) => expr.Call("MatMul",
            [x, expr.Call("Transpose", [w], Vector("perm", [1, 0]))]);
        // The three sequence operands share the same logical slot. Project once.
        string packed = Matrix(node.Input[0], node.Input[3]);
        graph.Node.AddRange(nodes);
        nodes.Clear();
        var heads = new NodeProto
        {
            Name = names.NewNode("packed"), Domain = node.Domain, Input = { packed, node.Input[4] }
        };
        string q = names.NewNode("q"), k = names.NewNode("k"), v = names.NewNode("v");
        LowerAttentionProjection(graph, heads, layout.Projected, [q, k, v]);

        // Q is already scaled, so the shared attention operation must not
        // apply inverse-sqrt scaling a second time.
        string context = names.NewNode("context");
        var attention = new NodeProto
        {
            Name = names.NewNode("attention"), OpType = "Attention", Domain = node.Domain,
            Input = { q, k, v }, Output = { context }
        };
        string? raw = probabilities != null && op.AverageWeights ? names.NewNode("scores") : probabilities;
        var spec = layout.Projected;
        LowerAttention(graph, attention, new Attention(scale: 1), [spec, spec, spec], raw);
        if (!op.ReturnWeights)
        {
            string batchFirst = expr.Call("Transpose", [context], Vector("perm", [0, 2, 1, 3]));
            string merged = expr.Call("Reshape", [batchFirst, expr.Vector(spec.Dimensions[0], spec.Dimensions[2], op.Width)]);
            expr.Assign(node.Output[0], "Add", [Matrix(merged, node.Input[5]), node.Input[6]]);
        }
        if (probabilities != null && op.AverageWeights)
            expr.Assign(probabilities, "ReduceMean", [raw!, expr.Vector(1)], Integer("keepdims", 0));
        graph.Node.AddRange(nodes);
    }
}
