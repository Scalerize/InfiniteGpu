using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerCombination(GraphProto graph, NodeProto node, ConvolutionCombination op)
    {
        var prefix = node.Name;
        var x = node.Input;
        string y = node.Output[0];
        var first = new NodeProto { OpType = "Conv", Name = prefix + "_conv", Input = { x[0],x[1] },
            Output = { prefix + "_main" } };
        if (op.Window.HasBias) first.Input.Add(x[2]);
        AddConvolutionAttributes(first, op.Window);
        graph.Node.Add(first);
        string current = first.Output[0];
        if (op.SecondOrder)
        {
            var second = new NodeProto { OpType = "Conv", Name = prefix + "_directions", Input = { x[3],x[4] },
                Output = { prefix + "_directional" } };
            AddConvolutionAttributes(second, op.Window);
            graph.Node.Add(second);
            graph.Node.Add(new NodeProto { OpType = "Add", Name = prefix + "_sum",
                Input = { current,second.Output[0] }, Output = { y } });
            return;
        }
        if (op.ResidualScale is float scale)
        {
            string scaled = x[^1];
            if (scale != 1)
            {
                var factor = new TensorProto { DataType = (int)ScalarType.Float32, Name = prefix + "_factor",
                    FloatData = { scale } };
                graph.Initializer.Add(factor);
                scaled = prefix + "_scaled";
                graph.Node.Add(new NodeProto { OpType = "Mul", Name = prefix + "_mul",
                    Input = { x[^1],factor.Name }, Output = { scaled } });
            }
            string sum = prefix + "_sum";
            graph.Node.Add(new NodeProto { OpType = "Add", Name = prefix + "_add",
                Input = { current,scaled }, Output = { sum } });
            current = sum;
        }
        graph.Node.Add(new NodeProto { OpType = "Relu", Name = prefix + "_activation",
            Input = { current }, Output = { y } });
    }
}
