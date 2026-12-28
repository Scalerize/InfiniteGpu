using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerSequencePadding(GraphProto graph, NodeProto node, SequencePadding op, TensorSpec[] inputs)
    {
        var layout = new SequencePaddingLayout(op, inputs);
        var nodes = new List<NodeProto>();
        var expr = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        int batch = op.BatchFirst ? 0 : 1;
        string unsqueeze = expr.Vector(batch);
        string? padAxis = null, scalar = null;
        if (layout.Padded > 0)
        {
            padAxis = op.BatchFirst ? unsqueeze : expr.Vector(0);
            scalar = inputs[0].Type == ScalarType.Int64 ? expr.Long(checked((long)op.Value)) :
                expr.Constant(new TensorProto { DataType = 1, FloatData = { (float)op.Value } });
        }
        string[] columns = new string[inputs.Length];
        for (int i = 0; i < inputs.Length; ++i)
        {
            string input = node.Input[i];
            long count = layout.MaximumLength - inputs[i].Dimensions[0];
            if (count != 0)
            {
                string pads = op.Left ? expr.Vector(count, 0) : expr.Vector(0, count);
                input = expr.Call("Pad", [input, pads, scalar!, padAxis!]);
            }
            columns[i] = expr.Call("Unsqueeze", [input, unsqueeze]);
        }
        expr.Assign(node.Output[0], "Concat", columns, Integer("axis", batch));
        graph.Node.AddRange(nodes);
    }
}
