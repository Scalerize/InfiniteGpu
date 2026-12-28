using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerSample(GraphProto graph, NodeProto node, RandomSample op)
    {
        if (op.Distribution == SampleDistribution.Bernoulli)
        {
            // The context-dependent ONNX function emits Greater(random, p) and drops
            // the seed. Compare a seeded uniform draw with p as specified by Bernoulli.
            string input = node.Input[0], output = node.Output[0];
            string uniform = node.Name + "_uniform";
            node.OpType = "RandomUniformLike";
            if (op.Seed is { } probabilitySeed) node.Attribute.Add(Float("seed", probabilitySeed));
            node.Output[0] = uniform;
            graph.Node.Add(node);
            string selected = op.Type == ScalarType.Bool ? output : node.Name + "_selected";
            graph.Node.Add(new NodeProto
            {
                OpType = "Less", Name = selected, Input = { uniform, input }, Output = { selected }
            });
            if (op.Type != ScalarType.Bool)
                graph.Node.Add(new NodeProto
                {
                    OpType = "Cast", Name = output, Input = { selected }, Output = { output },
                    Attribute = { Integer("to", (int)op.Type) }
                });
            return;
        }
        bool source = !op.Dimensions.IsEmpty;
        if (source)
        {
            node.Input.Clear();
            node.Attribute.Add(Vector("shape", op.Dimensions));
        }
        node.Attribute.Add(Integer("dtype", (int)op.Type));
        if (op.Seed is { } seed) node.Attribute.Add(Float("seed", seed));
        switch (op.Distribution)
        {
            case SampleDistribution.Normal:
                node.OpType = source ? "RandomNormal" : "RandomNormalLike";
                node.Attribute.Add(Float("mean", op.Location));
                node.Attribute.Add(Float("scale", op.Parameter));
                break;
            case SampleDistribution.Uniform:
                node.OpType = source ? "RandomUniform" : "RandomUniformLike";
                node.Attribute.Add(Float("low", op.Location));
                node.Attribute.Add(Float("high", op.Parameter));
                break;
            case SampleDistribution.Categorical:
                node.OpType = "Multinomial";
                node.Attribute.Add(Integer("sample_size", op.Samples));
                break;
            default: throw new InvalidDataException("Unknown random tensor distribution.");
        }
        graph.Node.Add(node);
    }
}
