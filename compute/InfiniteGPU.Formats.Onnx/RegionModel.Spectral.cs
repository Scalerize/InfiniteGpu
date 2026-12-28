using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerSpectrum(GraphProto graph, NodeProto node, SpectralTransform op,
        TensorSpec signal, bool directMl)
    {
        string Scalar(string suffix, int value)
        {
            string name = $"{node.Name}_{suffix}";
            graph.Initializer.Add(new TensorProto { Name = name, DataType = 7, Int64Data = { value } });
            return name;
        }

        node.Attribute.Add(Integer("onesided", op.OneSided ? 1 : 0));
        if (op.Kind == OperationKind.DFT)
        {
            node.Attribute.Add(Integer("inverse", op.Inverse ? 1 : 0));
            node.Input.Add(op.Length is int length ? Scalar("length", length) : "");
            node.Input.Add(Scalar("axis", op.Axis));
        }
        else
        {
            node.Input.Insert(1, Scalar("step", op.Step));
            if (op.Length is int width)
            {
                if (!op.Window) node.Input.Add("");
                node.Input.Add(Scalar("width", width));
            }
        }

        int Resolve(string name) => name == node.Input[0] || op.Window && name == node.Input[2] ? 1 : 7;
        var nodes = new List<NodeProto>();
        var expression = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        var lower = new SpectralExpression(node, Resolve, expression, 20, signal.Dimensions.Length,
            signal.Dimensions[^1], singlePrecision: directMl);
        if (lower.Expand()) graph.Node.AddRange(nodes);
        else graph.Node.Add(node);
    }
}
