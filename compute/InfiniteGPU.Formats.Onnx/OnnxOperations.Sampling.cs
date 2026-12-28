using InfiniteGPU.Compute.Operators;
using Onnx;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static RandomSample? Sampling(NodeProto node)
    {
        bool source = node.OpType is "RandomNormal" or "RandomUniform";
        if (node.Output is not [{ Length: > 0 }] ||
            (source ? node.Input.Count != 0 : node.Input is not [{ Length: > 0 }])) return null;
        var distribution = node.OpType switch
        {
            "RandomNormal" or "RandomNormalLike" => SampleDistribution.Normal,
            "RandomUniform" or "RandomUniformLike" => SampleDistribution.Uniform,
            "Multinomial" => SampleDistribution.Categorical,
            "Bernoulli" => SampleDistribution.Bernoulli,
            _ => throw new InvalidDataException("Unknown sampling operator.")
        };
        var type = distribution == SampleDistribution.Categorical ? ScalarType.Int32 : ScalarType.Float32;
        float? seed = null;
        float location = 0, parameter = 1;
        int count = 1;
        long[] shape = [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attribute in node.Attribute)
        {
            if (!seen.Add(attribute.Name) || attribute.RefAttrName.Length != 0) return null;
            switch (attribute)
            {
                case { Name: "dtype", Type: AttributeKind.Int, HasI: true, I: >= 0 and <= 255 }:
                    type = (ScalarType)attribute.I;
                    break;
                case { Name: "seed", Type: AttributeKind.Float, HasF: true }:
                    seed = attribute.F;
                    break;
                case { Name: "shape", Type: AttributeKind.Ints, Ints.Count: >= 1 and <= 16 } when source:
                    shape = [.. attribute.Ints];
                    break;
                case { Name: "mean", Type: AttributeKind.Float, HasF: true } when distribution == SampleDistribution.Normal:
                case { Name: "low", Type: AttributeKind.Float, HasF: true } when distribution == SampleDistribution.Uniform:
                    location = attribute.F;
                    break;
                case { Name: "scale", Type: AttributeKind.Float, HasF: true } when distribution == SampleDistribution.Normal:
                case { Name: "high", Type: AttributeKind.Float, HasF: true } when distribution == SampleDistribution.Uniform:
                    parameter = attribute.F;
                    break;
                case { Name: "sample_size", Type: AttributeKind.Int, HasI: true, I: >= 1 and <= int.MaxValue }
                    when distribution == SampleDistribution.Categorical:
                    count = (int)attribute.I;
                    break;
                default: return null;
            }
        }
        if (source && shape.Length == 0) return null;
        try { return new RandomSample(distribution, type, seed, location, parameter, count, shape); }
        catch (InvalidDataException) { return null; }
    }
}
