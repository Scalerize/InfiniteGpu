using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;
using AttributeKind = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.PartitionTests;

public sealed class ActivationTrainingTests
{
    [Theory]
    [InlineData("Gelu", "none")]
    [InlineData("Gelu", "tanh")]
    [InlineData("Mish")]
    [InlineData("Elu")]
    [InlineData("LeakyRelu")]
    [InlineData("Sigmoid")]
    [InlineData("Tanh")]
    public void ImportedGraphMatchesFiniteDifferencesAndProducesTrainingArtifacts(string name,
        string? approximation = null)
    {
        float[] data = [-2.7f, -.8f, -.125f, .43f, 1.8f];
        float[] bias = [.15f, -.07f, .03f, .2f, -.15f];
        float[] target = [.5f, -.22f, -.17f, .9f, .48f];
        var model = Model("activation");
        model.OpsetImport[0].Version = 20;
        var graph = model.Graph;
        graph.Input.Add(Tensor("signal", 1, "rows", data.Length));
        graph.Initializer.Add(new TensorProto { Name = "bias", DataType = 1, Dims = { bias.Length }, FloatData = { bias } });
        graph.Node.Add(Op("Add", ["signal", "bias"], "offset"));
        var activation = Op(name, ["offset"], "prediction");
        if (approximation != null)
            activation.Attribute.Add(new AttributeProto { Name = "approximate", Type = AttributeKind.String,
                S = ByteString.CopyFromUtf8(approximation) });
        if (name is "Elu" or "LeakyRelu")
            activation.Attribute.Add(new AttributeProto { Name = "alpha", Type = AttributeKind.Float, F = .21f });
        graph.Node.Add(activation);
        graph.Output.Add(Tensor("prediction", 1, "rows", data.Length));

        byte[] source = model.ToByteArray();
        var program = OnnxDifferentiation.Derive(source, new("mse", "prediction", "target"),
            ["bias"], ["signal"], "test"u8, 1 << 20, default);
        var artifacts = SgdCompiler.Compile(program.Graph, program.Manifest, 1 << 20, default);
        var manifest = CaptureManifest.Verify(artifacts.Attach(program.Manifest), program.Graph);
        manifest.TrainingArtifacts!.Verify(manifest, artifacts.Training, artifacts.Optimizer, artifacts.Checkpoint);

        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var original = new InferenceSession(source, options);
        using var derived = new InferenceSession(program.Graph, options);
        using var results = derived.Run([Input("signal", data, 1, data.Length), Input("target", target, 1, data.Length)]);
        var parameter = results.Single(r => r.Name == "gradient0").AsTensor<float>().ToArray();
        var input = results.Single(r => r.Name == "inputGradient0").AsTensor<float>().ToArray();
        Assert.Equal(parameter, input);
        Assert.Equal(data.Length, parameter.Length);
        const float delta = .001f;
        for (int i = 0; i < data.Length; ++i)
        {
            float value = data[i];
            data[i] = value - delta;
            double left = Objective();
            data[i] = value + delta;
            double right = Objective();
            data[i] = value;
            double expected = (right - left) / (2 * delta);
            Assert.InRange(Math.Abs(parameter[i] - expected), 0, .0003);
        }

        double Objective()
        {
            using var values = original.Run([Input("signal", data, 1, data.Length)]);
            return values.Single().AsTensor<float>().Zip(target, (y, t) => Math.Pow((double)y - t, 2)).Average();
        }
    }
}
