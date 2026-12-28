using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class BooleanPlacementTests
{
    private const int Budget = 1 << 20;

    [Theory]
    [InlineData(9, false)]
    [InlineData(11, false)]
    [InlineData(13, false)]
    [InlineData(15, true)]
    [InlineData(19, true)]
    public void DirectMlUsesNonzeroPredicatesOnlyWhenTheSourceOpsetSupportsThem(int opset, bool like)
    {
        var model = Model("truth");
        model.OpsetImport[0].Version = opset;
        var graph = model.Graph;
        graph.Input.Add(Tensor("__ig_zero_0", 1, 8));
        if (like) graph.Input.Add(Tensor("type", 9, 1));
        graph.Output.Add(Tensor("truth", 9, 8));
        var op = like ? Op("CastLike", ["__ig_zero_0", "type"], "truth") : Op("Cast", ["__ig_zero_0"], "truth");
        op.Name = "__ig_iszero_1";
        if (!like) op.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "to", I = 9 });
        graph.Node.Add(op);
        var source = model.ToByteArray();
        var values = Input<float>("__ig_zero_0", [0, -0f, -0.1f, 0.25f, -1, 256, float.NaN, float.NegativeInfinity], 8);
        NamedOnnxValue[] feeds = like ? [values, Input<bool>("type", [false], 1)] : [values];
        var admission = new ExecutionAdmission(source, Budget, Budget, default, prepareDirectMl: true);
        admission.Verify(feeds, default);
        Assert.Equal(source, admission.Executable);
        Assert.Equal(1, admission.Steps);
        Assert.Equal(opset >= 11, admission.DirectMlEligible);
        if (opset < 11)
        {
            Assert.Null(admission.DirectMlModel);
            return;
        }

        byte[] adapted = Assert.IsType<byte[]>(admission.DirectMlModel);
        var actual = ModelProto.Parser.ParseFrom(adapted);
        Assert.Equal(new[] { "Equal", "Not" }, actual.Graph.Node.Select(n => n.OpType));
        Assert.Single(actual.Graph.Initializer);
        Assert.Equal(opset, actual.OpsetImport[0].Version);
        Assert.Equal(source, model.ToByteArray());
        using var baseline = new InferenceSession(source);
        using var expected = baseline.Run(feeds);
        bool[] truth = [false, false, true, true, true, true, true, true];
        Assert.Equal(truth, expected.Single().AsTensor<bool>().ToArray());
        using var session = new InferenceSession(adapted);
        using var output = session.Run(feeds);
        Assert.Equal(truth, output.Single().AsTensor<bool>().ToArray());
        admission.Verify(feeds, default);
        Assert.Same(adapted, admission.DirectMlModel);
    }
}
