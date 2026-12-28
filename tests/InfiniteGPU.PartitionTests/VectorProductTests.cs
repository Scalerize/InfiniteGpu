using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class VectorProductTests
{
    private const int Budget = 1 << 20;

    [Theory]
    [InlineData(9, true, false)]
    [InlineData(11, false, true)]
    [InlineData(12, true, true)]
    [InlineData(13, true, false)]
    [InlineData(17, false, true)]
    [InlineData(21, true, true)]
    [InlineData(18, false, false)]
    public void PromotionsUseTheSourceOpsetAndNeverMutateTheInput(int opset, bool left, bool right)
    {
        var model = Model("vectors");
        var graph = model.Graph;
        model.OpsetImport[0].Version = opset;
        graph.Input.Add(Tensor("__ig_vector_0", 1, left ? [2] : [2, 2]));
        graph.Input.Add(Tensor("b", 1, right ? [2] : [2, 2]));
        graph.Output.Add(Tensor("out", 1, left && right ? [] : left || right ? [2] : [2, 2]));
        var op = Op("MatMul", ["__ig_vector_0", "b"], "out");
        op.Name = "__ig_vector_1";
        graph.Node.Add(op);
        var source = model.ToByteArray();
        NamedOnnxValue[] feeds =
        [
            Input<float>("__ig_vector_0", left ? [2, 3] : [1, 2, -1, 3], left ? [2] : [2, 2]),
            Input<float>("b", right ? [2, 3] : [1, 2, -1, 3], right ? [2] : [2, 2])
        ];
        var admission = new ExecutionAdmission(source, Budget, Budget, default, prepareDirectMl: true);
        admission.Verify(feeds, default);
        Assert.True(admission.DirectMlEligible);
        Assert.Equal(1, admission.Steps);
        Assert.Equal(model.ToByteArray(), source);
        Assert.Equal(source, admission.Executable);
        if (!left && !right)
        {
            Assert.Null(admission.DirectMlModel);
            return;
        }

        byte[] promoted = Assert.IsType<byte[]>(admission.DirectMlModel);
        var adapted = ModelProto.Parser.ParseFrom(promoted).Graph;
        Assert.Single(adapted.Node, n => n.OpType == "MatMul");
        Assert.Equal(left && right ? 2 : 1, adapted.Node.Count(n => n.OpType == "Unsqueeze"));
        Assert.Equal("Squeeze", adapted.Node.Last().OpType);
        foreach (var shape in adapted.Node.Where(n => n.OpType != "MatMul"))
        {
            Assert.Equal(opset < 13 ? 1 : 2, shape.Input.Count);
            Assert.Equal(opset < 13 ? 1 : 0, shape.Attribute.Count);
        }
        using var reference = new InferenceSession(source);
        using var accelerated = new InferenceSession(promoted);
        using var expected = reference.Run(feeds);
        using var actual = accelerated.Run(feeds);
        Assert.Equal(expected.Single().AsTensor<float>().ToArray(), actual.Single().AsTensor<float>().ToArray());
        Assert.Equal(expected.Single().AsTensor<float>().Dimensions.ToArray(), actual.Single().AsTensor<float>().Dimensions.ToArray());
        admission.Verify(feeds, default);
        Assert.Same(promoted, admission.DirectMlModel);

        var cpu = new ExecutionAdmission(source, Budget, Budget, default);
        cpu.Verify(feeds, default);
        Assert.Null(cpu.DirectMlModel);
        Assert.Equal(source, cpu.Executable);
    }
}
