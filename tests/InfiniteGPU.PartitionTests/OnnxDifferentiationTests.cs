using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.PartitionTests;

public sealed class OnnxDifferentiationTests
{
    [Theory]
    [InlineData(1, 1, 1, 2, 1, "NOTSET")]
    [InlineData(1, 2, 3, 2, 1, "NOTSET")]
    [InlineData(2, 2, 2, 1, 2, "NOTSET")]
    [InlineData(2, 2, 2, 2, 1, "SAME_UPPER")]
    [InlineData(2, 2, 3, 2, 1, "SAME_LOWER")]
    [InlineData(3, 1, 2, 2, 1, "VALID")]
    [InlineData(3, 2, 1, 1, 1, "NOTSET")]
    public void ConvolutionDifferentiatesEveryTapAndBatch(int rank, int groups, int batch, int stride, int dilation,
        string mode)
    {
        int channels = 2 * groups, filters = 3 * groups;
        int[] input = [6, 5, 4], kernel = [3, 2, 2];
        input = input[..rank];
        kernel = kernel[..rank];
        var start = new int[rank];
        var end = new int[rank];
        var output = new int[rank];
        for (int j = 0; j < rank; j++)
        {
            int extent = dilation * (kernel[j] - 1) + 1;
            if (mode.StartsWith("SAME", StringComparison.Ordinal))
            {
                output[j] = (input[j] + stride - 1) / stride;
                int total = Math.Max(0, (output[j] - 1) * stride + extent - input[j]);
                start[j] = mode == "SAME_LOWER" ? (total + 1) / 2 : total / 2;
                end[j] = total - start[j];
            }
            else
            {
                if (mode == "NOTSET") { start[j] = j % 2; end[j] = 1 - start[j]; }
                output[j] = (input[j] + start[j] + end[j] - extent) / stride + 1;
            }
        }

        int inputLength = Volume(input), taps = Volume(kernel), width = Volume(output);
        float[] x = Values(batch * channels * inputLength, 3);
        float[] w = Values(filters * 2 * taps, 5);
        float[] bias = Values(filters, 7);
        float[] target = Values(batch * filters * width, 11);
        var model = Model("grouped");
        var graph = model.Graph;
        graph.Input.Add(Tensor("signal", 1, ["rows", channels, .. input.Cast<object>()]));
        graph.Initializer.Add(new TensorProto { Name = "weight", DataType = 1,
            Dims = { filters, 2, kernel.Select(n => (long)n) }, FloatData = { w } });
        graph.Initializer.Add(new TensorProto { Name = "bias", DataType = 1, Dims = { filters }, FloatData = { bias } });
        var conv = Op("Conv", ["signal", "weight", "bias"], "prediction");
        conv.Attribute.Add(new AttributeProto { Name = "group", Type = AttributeKind.Int, I = groups });
        conv.Attribute.Add(Vector("strides", Enumerable.Repeat(stride, rank)));
        conv.Attribute.Add(Vector("dilations", Enumerable.Repeat(dilation, rank)));
        if (mode == "NOTSET") conv.Attribute.Add(Vector("pads", start.Concat(end)));
        else conv.Attribute.Add(new AttributeProto { Name = "auto_pad", Type = AttributeKind.String, S = ByteString.CopyFromUtf8(mode) });
        graph.Node.Add(conv);
        graph.Output.Add(Tensor("prediction", 1, ["rows", filters, .. output.Cast<object>()]));

        var program = OnnxDifferentiation.Derive(model.ToByteArray(), new("mse", "prediction", "target"),
            ["weight", "bias"], ["signal"], "test"u8, 8 << 20, default);
        var artifacts = SgdCompiler.Compile(program.Graph, program.Manifest, 8 << 20, default);
        var manifest = CaptureManifest.Verify(artifacts.Attach(program.Manifest), program.Graph);
        manifest.TrainingArtifacts!.Verify(manifest,
            artifacts.Training, artifacts.Optimizer, artifacts.Checkpoint);

        var dx = new double[x.Length];
        var dw = new double[w.Length];
        var db = new double[bias.Length];
        var y = new double[target.Length];
        double loss = 0;
        for (int row = 0; row < batch; row++)
        for (int filter = 0; filter < filters; filter++)
        for (int position = 0; position < width; position++)
        {
            int result = (row * filters + filter) * width + position;
            y[result] = bias[filter];
            var pairs = new List<(int Source, int Weight)>();
            for (int channel = 0; channel < 2; channel++)
            for (int tap = 0; tap < taps; tap++)
            {
                int offset = Offset(position, tap);
                if (offset < 0) continue;
                int source = (row * channels + filter / 3 * 2 + channel) * inputLength + offset;
                int weight = (filter * 2 + channel) * taps + tap;
                y[result] += (double)x[source] * w[weight];
                pairs.Add((source, weight));
            }
            double distance = y[result] - target[result];
            loss += distance * distance / y.Length;
            double delta = 2 * distance / y.Length;
            db[filter] += delta;
            foreach (var (source, weight) in pairs)
            {
                dx[source] += w[weight] * delta;
                dw[weight] += x[source] * delta;
            }
        }

        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(program.Graph, options);
        using var resultSet = session.Run([Input("signal", x, [batch, channels, .. input]),
            Input("target", target, [batch, filters, .. output])]);
        Compare("prediction", y);
        Compare("loss", [loss]);
        Compare("gradient0", dw);
        Compare("gradient1", db);
        Compare("inputGradient0", dx);

        int Offset(int outputIndex, int tapIndex)
        {
            int linear = 0, product = 1;
            for (int j = rank - 1; j >= 0; j--)
            {
                int coordinate = outputIndex % output[j] * stride + tapIndex % kernel[j] * dilation - start[j];
                outputIndex /= output[j];
                tapIndex /= kernel[j];
                if (coordinate < 0 || coordinate >= input[j]) return -1;
                linear += coordinate * product;
                product *= input[j];
            }
            return linear;
        }

        void Compare(string name, double[] expected)
        {
            var actual = resultSet.Single(x => x.Name == name).AsTensor<float>().ToArray();
            Assert.Equal(expected.Length, actual.Length);
            for (int i = 0; i < actual.Length; i++)
                Assert.True(Math.Abs(actual[i] - expected[i]) < 3e-5, $"{name}[{i}] {actual[i]} vs {expected[i]}");
        }
    }

    private static AttributeProto Vector(string name, IEnumerable<int> values) =>
        new() { Name = name, Type = AttributeKind.Ints, Ints = { values.Select(x => (long)x) } };

    private static int Volume(int[] dimensions) => dimensions.Aggregate(1, (volume, axis) => volume * axis);

    private static float[] Values(int length, int factor) =>
        Enumerable.Range(0, length).Select(i => ((i * factor + 2) % 17 - 8) * 0.0625f).ToArray();
}
