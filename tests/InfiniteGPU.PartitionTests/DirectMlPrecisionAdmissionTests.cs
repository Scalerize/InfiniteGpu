using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class DirectMlPrecisionAdmissionTests
{
    [Theory]
    [InlineData("Asin", 7)]
    [InlineData("Atan", 7)]
    [InlineData("Asin", 9)]
    [InlineData("Atan", 9)]
    [InlineData("Asinh", 9)]
    [InlineData("Asin", 18)]
    [InlineData("Atan", 18)]
    [InlineData("Asinh", 18)]
    public void OnlyTheDirectMlCopyGetsTheCorrection(string op, int opset)
    {
        const int budget = 1 << 20;
        var model = Model("precision");
        model.OpsetImport[0].Version = opset;
        var graph = model.Graph;
        float[] data = [0, -0f, 0.0001f, -0.003f, 0.125f, -0.4f, -1, 1, 81000f, -1e20f,
            float.NaN, float.PositiveInfinity, float.NegativeInfinity];
        graph.Input.Add(Tensor("__ig_op_0", 1, data.Length));
        graph.Output.Add(Tensor("out", 1, data.Length));
        var node = Op(op, ["__ig_op_0"], "out");
        node.Name = "__ig_scalar_1";
        graph.Node.Add(node);
        var source = model.ToByteArray();
        NamedOnnxValue[] feeds = [Input<float>("__ig_op_0", data, data.Length)];
        var admission = new ExecutionAdmission(source, budget, budget, default, prepareDirectMl: true);
        admission.Verify(feeds, default);
        Assert.Equal(source, admission.Executable);
        Assert.Equal(1, admission.Steps);
        Assert.Equal(opset >= 9, admission.DirectMlEligible);
        if (opset < 9)
        {
            Assert.Null(admission.DirectMlModel);
            return;
        }

        byte[] adapted = Assert.IsType<byte[]>(admission.DirectMlModel);
        var actual = ModelProto.Parser.ParseFrom(adapted);
        Assert.Equal("Where", actual.Graph.Node[^1].OpType);
        Assert.Equal(node.Name, actual.Graph.Node[^1].Name);
        Assert.Equal("out", Assert.Single(actual.Graph.Node[^1].Output));
        Assert.Equal(opset, actual.OpsetImport[0].Version);
        Assert.Equal(source, model.ToByteArray());
        using var baseline = new InferenceSession(source);
        using var original = baseline.Run(feeds);
        using var session = new InferenceSession(adapted);
        using var output = session.Run(feeds);
        float[] expected = original.Single().AsTensor<float>().ToArray();
        float[] observed = output.Single().AsTensor<float>().ToArray();
        Assert.Equal(expected.Length, observed.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            float a = expected[i], b = observed[i];
            if (!float.IsFinite(a)) Assert.Equal(a, b);
            else Assert.InRange(MathF.Abs(a - b), 0, 5e-5f + 1e-4f * MathF.Abs(a));
        }
        admission.Verify(feeds, default);
        Assert.Same(adapted, admission.DirectMlModel);
    }
}
