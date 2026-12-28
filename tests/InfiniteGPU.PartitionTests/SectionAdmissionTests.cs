using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class SectionAdmissionTests
{
    [Theory]
    [InlineData(7, 6)]
    [InlineData(11, 6)]
    [InlineData(13, 6)]
    [InlineData(18, 8)]
    public void TheShapeCheckerAndRuntimeAgreeOnEveryPort(int version, int width)
    {
        var model = Split(version, width);
        byte[] source = model.ToByteArray();
        var input = new[] { Input("x", Enumerable.Range(1, width).Select(i => (float)i).ToArray(), width) };
        var admission = new ExecutionAdmission(source, 1 << 22, 1 << 20, default);
        admission.Verify(input, default);
        Assert.Equal(model.ToByteArray(), source);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(admission.Executable, options);
        using var outputs = session.Run(input);
        Assert.Equal(3, outputs.Count);
        Assert.Equal(width == 8 ? new[] { 3, 3, 2 } : [2, 2, 2],
            outputs.Select(t => t.AsTensor<float>().Length).Select(n => checked((int)n)));
        Assert.Equal(Enumerable.Range(1, width).Select(i => (float)i), outputs.SelectMany(o => o.AsTensor<float>()));
    }

    [Theory]
    [InlineData(13, 8, 0)]
    [InlineData(18, 8, 2)]
    [InlineData(18, 8, 4)]
    public void InvalidPortCountOrUnequalEarlySplitIsRejectedBeforeOrt(int version, int width, int declared)
    {
        var model = Split(version, width);
        if (declared != 0) model.Graph.Node[0].Attribute.Single().I = declared;
        var admission = new ExecutionAdmission(model.ToByteArray(), 1 << 22, 1 << 20, default);
        var input = new[] { Input("x", new float[width], width) };
        Assert.Throws<InvalidDataException>(() => admission.Verify(input, default));
    }

    private static ModelProto Split(int version, int width)
    {
        var model = Model();
        model.OpsetImport[0].Version = version;
        model.Graph.Input.Add(Tensor("x", 1, width));
        var node = new NodeProto { OpType = "Split", Input = { "x" }, Output = { "a", "b", "c" } };
        if (version >= 18)
            node.Attribute.Add(new AttributeProto { Name = "num_outputs", Type = AttributeProto.Types.AttributeType.Int, I = 3 });
        model.Graph.Node.Add(node);
        model.Graph.Output.Add(Tensor("a", 1, width == 8 ? 3 : 2));
        model.Graph.Output.Add(Tensor("b", 1, width == 8 ? 3 : 2));
        model.Graph.Output.Add(Tensor("c", 1, 2));
        return model;
    }
}
