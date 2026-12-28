using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerEncoder(GraphProto graph, NodeProto node, TransformerEncoder op, EncoderLayout layout)
    {
        var names = new RegionNames(node.Name);
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, names, nodes);
        var input = node.Input;
        string Normalize(string x, int w) => expr.Call("LayerNormalization",
            [x, input[w], input[w + 1]], Integer("axis", op.Norm.Axis), Float("epsilon", op.Norm.Epsilon));
        string Affine(string x, int w) => expr.Call("Add", [expr.Call("MatMul",
            [x, expr.Call("Transpose", [input[w]], Vector("perm", [1, 0]))]), input[w + 1]]);

        string value = op.NormFirst ? Normalize(input[0], 5) : input[0];
        graph.Node.AddRange(nodes);
        nodes.Clear();
        var context = new NodeProto
        {
            Name = names.NewNode("self"), Domain = node.Domain,
            Input = { value, value, value, input[1], input[2], input[3], input[4] },
            Output = { names.NewNode("context") }
        };
        LowerSelfAttention(graph, context, op.Attention, layout.Attention, null);

        string residual = expr.Call("Add", [input[0], context.Output[0]]);
        if (!op.NormFirst) residual = Normalize(residual, 5);
        string hidden = Affine(op.NormFirst ? Normalize(residual, 7) : residual, 9);
        string feed = Affine(expr.Call(op.UseGelu ? "Gelu" : "Relu", [hidden]), 11);
        if (op.NormFirst)
            expr.Assign(node.Output[0], "Add", [residual, feed]);
        else
            expr.Assign(node.Output[0], "LayerNormalization", [expr.Call("Add", [residual, feed]), input[7], input[8]],
                Integer("axis", op.Norm.Axis), Float("epsilon", op.Norm.Epsilon));
        graph.Node.AddRange(nodes);
    }
}
