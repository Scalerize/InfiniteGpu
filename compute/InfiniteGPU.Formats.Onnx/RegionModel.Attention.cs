using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerAttention(GraphProto graph, NodeProto node, Attention op, TensorSpec[] inputs,
        string? pairedWeights)
    {
        var layout = AttentionLayout.Resolve(op, inputs);
        var g = layout.Geometry;
        var nodes = new List<NodeProto>();
        var names = new RegionNames(node.Name);
        var expr = new OnnxExpression(node.Domain, names, nodes);
        int rank = g.ExplicitHeads ? 4 : 3;
        if (op.ReturnWeights || pairedWeights != null)
        {
            string weights = pairedWeights ?? node.Output[0];
            if (op.ReturnWeights) node.Output[0] = names.NewNode("context");
            // Leave both optional cache ports unbound. Mode 3 selects the
            // probabilities after softmax, not raw query-key products.
            node.Output.AddRange([string.Empty, string.Empty, weights]);
            node.Attribute.Add(Integer("qk_matmul_output_mode", 3));
        }
        if (op.Scale is { } scale) node.Attribute.Add(Float("scale", scale));
        if (op.SoftCap > 0) node.Attribute.Add(Float("softcap", op.SoftCap));
        if (op.Causal) node.Attribute.Add(Integer("is_causal", 1));
        if (!g.ExplicitHeads)
        {
            node.Attribute.Add(Integer("q_num_heads", g.Heads));
            node.Attribute.Add(Integer("kv_num_heads", layout.RepeatHeads ? g.Heads : g.KeyHeads));
        }

        if (op.HasPast)
        {
            if (!op.Masked) node.Input.Insert(3, string.Empty);
            // The fused CPU provider requires both present ports when reading a cache.
            // These private values are never presented as user-selected outputs.
            node.Output.Add(names.NewNode("present_key"));
            node.Output.Add(names.NewNode("present_value"));
        }

        if (layout.RepeatHeads)
        {
            for (int i = 1; i <= 2; i++)
            {
                long width = i == 1 ? g.KeyWidth : g.ValueWidth;
                node.Input[i] = Repeat(node.Input[i], rank, width);
                if (op.HasPast) node.Input[i + 3] = Repeat(node.Input[i + 3], 4, width);
            }
        }

        if (op.Masked || op.Causal)
            AttentionModel.Expand(node, names, nodes, (int)ScalarType.Float32, rank,
                op.Masked ? (int)inputs[3].Type : 0, layout.PadMask);
        else nodes.Add(node);
        graph.Node.AddRange(nodes);

        string Repeat(string input, int dimensions, long width) =>
            AttentionModel.RepeatHeads(input, dimensions, width, g.Heads, g.KeyHeads,
                (operation, tensor, shape) => expr.Call(operation, [tensor, expr.Vector(shape)]));
    }
}
