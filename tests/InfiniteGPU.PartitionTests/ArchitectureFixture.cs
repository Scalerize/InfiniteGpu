using Microsoft.ML.OnnxRuntime;
using Onnx;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

/// <summary>Independent numerical oracles. No model repository, exporter or reference runtime is involved.</summary>
internal sealed partial record ArchitectureFixture(ModelProto Program, NamedOnnxValue[] Inputs, NamedOnnxValue[] Expected)
{
    internal const int Rows = 7, Batches = 3;

    internal static ArchitectureFixture Create(string name) => name switch
    {
        "temporal" => Temporal(),
        "chamfer" => Chamfer(),
        "volume" => Volume(),
        "recurrence" => Rotation(),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    // The full batch, the channel groups and the inference width all have different remainders.
    private static ArchitectureFixture Temporal()
    {
        const int channels = 3, outputs = 9, samples = 45, kernel = 5, length = samples - kernel + 1;
        var program = Model("temporal");
        var graph = program.Graph;
        graph.Input.Add(Tensor("signal", 1, "batch", channels, samples));
        graph.Input.Add(Tensor("correction", 1, "batch", outputs, 1));
        graph.Output.Add(Tensor("features", 1, "batch", outputs * 2));
        var signal = Values(Rows * channels * samples, 11);
        var correction = Values(Rows * outputs, 19);
        var filters = Values(outputs * kernel, 3);
        var offsets = Values(outputs, 5);
        graph.Initializer.Add(new TensorProto { Name = "filters", DataType = 1,
            Dims = { outputs, 1, kernel }, FloatData = { filters } });
        graph.Initializer.Add(new TensorProto { Name = "bias", DataType = 1,
            Dims = { outputs }, FloatData = { offsets } });
        var conv = Op("Conv", ["signal", "filters", "bias"], "filtered");
        conv.Attribute.Add(Int("group", channels));
        graph.Node.Add(conv);
        graph.Node.Add(Op("Add", ["filtered", "correction"], "corrected"));
        graph.Node.Add(Op("Relu", ["corrected"], "response"));
        graph.Node.Add(Reduce("ReduceMean", "response", "mean", 2));
        graph.Node.Add(Reduce("ReduceMax", "response", "peak", 2));
        var join = Op("Concat", ["mean", "peak"], "features");
        join.Attribute.Add(Int("axis", 1));
        graph.Node.Add(join);

        var features = new float[Rows * outputs * 2];
        for (int row = 0; row < Rows; row++)
        for (int channel = 0; channel < outputs; channel++)
        {
            int source = (row * channels + channel / (outputs / channels)) * samples;
            int column = row * outputs * 2 + channel;
            double sum = 0, peak = 0;
            for (int time = 0; time < length; time++)
            {
                double value = offsets[channel] + correction[row * outputs + channel];
                for (int tap = 0; tap < kernel; tap++)
                    value += filters[channel * kernel + tap] * signal[source + time + tap];
                sum += Math.Max(0, value);
                peak = Math.Max(peak, value);
            }
            features[column] = (float)(sum / length);
            features[column + outputs] = (float)peak;
        }
        return new(program, [Input("signal", signal, Rows, channels, samples),
            Input("correction", correction, Rows, outputs, 1)], [Input("features", features, Rows, outputs * 2)]);
    }

    // The graph uses the matrix identity for distances. The oracle computes distances directly
    // from coordinate differences, then searches for neighbours in both directions.
    private static ArchitectureFixture Chamfer()
    {
        const int points = 17, anchors = 11, dimensions = 3;
        var program = Model("chamfer");
        var graph = program.Graph;
        graph.Input.Add(Tensor("cloud", 1, "batch", points, dimensions));
        graph.Input.Add(Tensor("basis", 1, "batch", anchors, dimensions));
        graph.Output.Add(Tensor("nearest", 1, "batch", points));
        graph.Output.Add(Tensor("distance", 1, "batch", 1));
        graph.Node.Add(Transpose("basis", "columns"));
        graph.Node.Add(Op("MatMul", ["cloud", "columns"], "xy"));
        graph.Node.Add(Op("Add", ["xy", "xy"], "twice"));
        graph.Node.Add(Reduce("ReduceSumSquare", "cloud", "xx", 2, keep: true));
        graph.Node.Add(Reduce("ReduceSumSquare", "columns", "yy", 1, keep: true));
        graph.Node.Add(Op("Add", ["xx", "yy"], "norms"));
        graph.Node.Add(Op("Sub", ["norms", "twice"], "squared"));
        graph.Node.Add(Reduce("ReduceMin", "squared", "nearest", 2));
        graph.Node.Add(Reduce("ReduceMin", "squared", "reverse", 1));
        graph.Node.Add(Reduce("ReduceMean", "nearest", "forwardMean", 1, keep: true));
        graph.Node.Add(Reduce("ReduceMean", "reverse", "reverseMean", 1, keep: true));
        graph.Node.Add(Op("Add", ["forwardMean", "reverseMean"], "distance"));

        var cloud = Values(Rows * points * dimensions, 7);
        var basis = Values(Rows * anchors * dimensions, 23);
        var nearest = Enumerable.Repeat(float.PositiveInfinity, Rows * points).ToArray();
        var reverse = new float[anchors];
        var distance = new float[Rows];
        for (int row = 0; row < Rows; row++)
        {
            Array.Fill(reverse, float.PositiveInfinity);
            for (int point = 0; point < points; point++)
            for (int anchor = 0; anchor < anchors; anchor++)
            {
                float squared = 0;
                for (int coordinate = 0; coordinate < dimensions; coordinate++)
                {
                    float delta = cloud[(row * points + point) * dimensions + coordinate]
                        - basis[(row * anchors + anchor) * dimensions + coordinate];
                    squared += delta * delta;
                }
                reverse[anchor] = Math.Min(reverse[anchor], squared);
                int index = row * points + point;
                nearest[index] = Math.Min(nearest[index], squared);
            }
            distance[row] = nearest.AsSpan(row * points, points).ToArray().Average() + reverse.Average();
        }
        return new(program, [Input("cloud", cloud, Rows, points, dimensions), Input("basis", basis, Rows, anchors, dimensions)],
            [Input("nearest", nearest, Rows, points), Input("distance", distance, Rows, 1)]);
    }

    private static float[] Values(int size, int seed) => Enumerable.Range(0, size)
        .Select(index => ((index * seed + 13 * (index / 31)) % 127 - 63) / 64f).ToArray();

    private static AttributeProto Int(string name, int value) =>
        new() { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = value };

    private static NodeProto Reduce(string operation, string source, string destination, int axis, bool keep = false,
        params long[] additional)
    {
        var node = Op(operation, [source], destination);
        node.Attribute.Add(new AttributeProto
            { Name = "axes", Type = AttributeProto.Types.AttributeType.Ints, Ints = { axis, additional } });
        node.Attribute.Add(Int("keepdims", keep ? 1 : 0));
        return node;
    }

    private static NodeProto Transpose(string source, string destination)
    {
        var node = Op("Transpose", [source], destination);
        node.Attribute.Add(new AttributeProto
            { Name = "perm", Type = AttributeProto.Types.AttributeType.Ints, Ints = { 0, 2, 1 } });
        return node;
    }
}
