using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class RecurrentPlacementTests
{
    private const int Budget = 8 << 20;

    [Theory]
    [InlineData("LSTM", 4, 18)]
    [InlineData("GRU", 3, 14)]
    [InlineData("RNN", 1, 11)]
    public void TheStandaloneWorkerKeepsBothStatesAndTheOriginalModel(string name, int gates, int opset)
    {
        var model = Model("sequence");
        model.OpsetImport[0].Version = opset;
        var graph = model.Graph;
        graph.Input.Add(Tensor("__ig_value_0", 1, 3, 2, 1));
        graph.Input.Add(Tensor("weights", 1, 1, gates, 1));
        graph.Input.Add(Tensor("recurrent", 1, 1, gates, 1));
        graph.Input.Add(Tensor("initial", 1, 1, 2, 1));
        graph.Output.Add(Tensor("sequence", 1, 3, 1, 2, 1));
        graph.Output.Add(Tensor("hidden", 1, 1, 2, 1));
        var op = Op(name, ["__ig_value_0", "weights", "recurrent", "", "", "initial"], "sequence");
        op.Name = "__ig_value_1";
        op.Output.Add("hidden");
        if (name == "LSTM")
        {
            op.Input.Add("initial");
            op.Output.Add("cell");
            graph.Output.Add(Tensor("cell", 1, 1, 2, 1));
        }
        op.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "hidden_size", I = 1 });
        graph.Node.Add(op);
        byte[] source = model.ToByteArray();
        NamedOnnxValue[] feeds = [
            Input<float>("__ig_value_0", [1f, 0, -.5f, .25f, .125f, -1f], 3, 2, 1),
            Input<float>("weights", Enumerable.Range(1, gates).Select(n => n * .25f).ToArray(), 1, gates, 1),
            Input<float>("recurrent", Enumerable.Range(1, gates).Select(n => n * -.125f).ToArray(), 1, gates, 1),
            Input<float>("initial", [-.5f, .25f], 1, 2, 1)];
        var admission = new ExecutionAdmission(source, Budget, Budget, default, prepareDirectMl: true, prepareNpu: true);
        admission.Verify(feeds, default);
        Assert.True(admission.DirectMlEligible);
        Assert.Equal(24L * gates, admission.Arithmetic.MatMul);
        Assert.Equal(24d * gates + 6d * (6 * gates + (name == "LSTM" ? 2 : 1)), admission.Operations);
        Assert.Equal(source, admission.Executable);
        Assert.Equal(source, model.ToByteArray());
        var adapted = Assert.IsType<byte[]>(admission.DirectMlModel);
        Assert.Same(adapted, admission.NpuExpansion);
        var standalone = new ExecutionAdmission(source, Budget, Budget, default, prepareNpu: true);
        standalone.Verify(feeds, default);
        Assert.Null(standalone.DirectMlModel);
        Assert.False(standalone.DirectMlEligible);
        Assert.Equal(adapted, standalone.NpuExpansion);
        var replacement = ModelProto.Parser.ParseFrom(adapted);
        Assert.DoesNotContain(replacement.Graph.Node, n => n.OpType == name);
        Assert.Contains(replacement.Graph.Node, n => n.OpType == "MatMul");
        Assert.Equal(opset, replacement.OpsetImport[0].Version);

        using var baseline = new InferenceSession(source);
        using var expected = baseline.Run(feeds);
        var common = Assert.IsType<byte[]>(admission.CommonModel);
        var shared = ModelProto.Parser.ParseFrom(common);
        Assert.Single(shared.Graph.Node, n => n.OpType == name);
        foreach (byte[] graphBytes in new[] { adapted, common })
        {
            using var session = new InferenceSession(graphBytes);
            using var actual = session.Run(feeds);
            Assert.Equal(expected.Count, actual.Count);
            foreach (var value in expected)
            {
                var output = actual.Single(x => x.Name == value.Name).AsTensor<float>();
                Assert.Equal(value.AsTensor<float>().Dimensions.ToArray(), output.Dimensions.ToArray());
                foreach (var (reference, result) in value.AsTensor<float>().Zip(output))
                    Assert.InRange(MathF.Abs(reference - result), 0f, 1e-5f);
            }
        }
        admission.Verify(feeds, default);
        Assert.Same(adapted, admission.DirectMlModel);
    }
}
