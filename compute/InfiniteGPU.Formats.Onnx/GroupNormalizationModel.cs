using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

/// <summary>Opset 18, centered variance, per-channel affine parameters and
/// optional saved statistics. Legacy GroupNormalization has different scales.</summary>
internal static class GroupNormalizationModel
{
    // A null group count normalizes the entire batch per channel. Both paths
    // compute the centered variance and may retain exactly the same statistics.
    internal static void Lower(GraphProto graph, NodeProto output, TensorSpec input, long? groups, float epsilon,
        string?[] projections, float? momentum = null)
    {
        var shape = input.Dimensions;
        string prefix = output.Name + "_";
        string axes = Vector("axes", groups.HasValue ? [2] : [0, .. Enumerable.Range(2, shape.Length - 2).Select(i => (long)i)]);
        string x = groups is long g
            ? Node("groups", "Reshape", output.Input[0], Vector("group_shape", [shape[0], g, -1]))
            : output.Input[0];
        string mean = Node("mean", "ReduceMean", x, axes);
        if (projections[1] is { } savedMean) Save(mean, savedMean);
        bool normalize = projections[0] != null || projections[2] != null;
        if (momentum is float rate && projections[3] is string nextMean)
            Blend(mean, output.Input[3], rate, rate, nextMean, "mean");
        if (!normalize && (momentum == null || projections[4] == null)) return;
        string centered = Node("centered", "Sub", x, mean);
        string squares = Node("squares", "Mul", centered, centered);
        string variance = Node("variance", "ReduceMean", squares, axes);
        if (momentum is float update && projections[4] is string nextVariance)
        {
            long samples = input.Bytes / sizeof(float) / shape[1];
            // Running variance uses Bessel's correction, unlike the variance
            // used to normalize the batch and to save its inverse deviation.
            Blend(variance, output.Input[4], update, (float)((double)update * samples / (samples - 1)),
                nextVariance, "variance");
        }
        if (!normalize) return;
        string offset = Scalar("epsilon", epsilon);
        string denominator = Node("deviation", "Sqrt", Node("regularized", "Add", variance, offset));
        if (projections[2] is { } inverse) Save(Node("inverse", "Reciprocal", denominator), inverse);
        if (projections[0] == null) return;

        long[] broadcast = new long[shape.Length];
        Array.Fill(broadcast, 1L);
        broadcast[1] = shape[1];
        string affine = Vector("affine_shape", broadcast);
        string normalized = Node("normalized", "Div", centered, denominator);
        string channels = groups.HasValue
            ? Node("channels", "Reshape", normalized, Vector("original_shape", [.. shape])) : normalized;
        string scale = Node("scale", "Reshape", output.Input[1], affine);
        string bias = Node("bias", "Reshape", output.Input[2], affine);
        output.OpType = "Add";
        output.Input.Clear();
        output.Input.Add(Node("scaled", "Mul", channels, scale));
        output.Input.Add(bias);
        graph.Node.Add(output);

        void Blend(string sample, string previous, float rate, float factor, string target, string label)
        {
            string value = Node(label + "_current", "Squeeze", sample, axes);
            string fresh = Node(label + "_fresh", "Mul", value, Scalar(label + "_rate", factor));
            string retained = Node(label + "_old", "Mul", previous, Scalar(label + "_retention", 1f - rate));
            graph.Node.Add(new NodeProto { OpType = "Add", Input = { fresh, retained }, Output = { target } });
        }

        string Scalar(string name, float scalar)
        {
            graph.Initializer.Add(new TensorProto
            {
                Name = prefix + name, DataType = (int)ScalarType.Float32, FloatData = { scalar }
            });
            return prefix + name;
        }

        void Save(string value, string name) =>
            graph.Node.Add(new NodeProto { OpType = "Squeeze", Input = { value, axes }, Output = { name } });

        string Vector(string name, long[] values)
        {
            var tensor = new TensorProto
            {
                Name = prefix + name, DataType = (int)ScalarType.Int64, Dims = { values.Length }
            };
            tensor.Int64Data.AddRange(values);
            graph.Initializer.Add(tensor);
            return tensor.Name;
        }

        string Node(string name, string kind, params string[] operands)
        {
            string value = prefix + name;
            var node = new NodeProto { OpType = kind, Name = value, Output = { value } };
            node.Input.AddRange(operands);
            graph.Node.Add(node);
            return value;
        }
    }
}
