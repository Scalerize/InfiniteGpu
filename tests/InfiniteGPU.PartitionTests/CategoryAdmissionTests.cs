using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class CategoryAdmissionTests
{
    [Theory]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(18)]
    public void OneHotHonorsTheSourceLabelPolicyBeforeNativeExecution(int version)
    {
        var model = Model();
        model.OpsetImport[0].Version = version;
        model.Graph.Input.Add(Tensor("labels", 7, 7));
        model.Graph.Initializer.Add(new TensorProto { Name = "classes", DataType = 7, Int64Data = { 3 } });
        model.Graph.Initializer.Add(new TensorProto { Name = "values", DataType = 1, Dims = { 2 }, FloatData = { -2, 7 } });
        model.Graph.Node.Add(Op("OneHot", ["labels", "classes", "values"], "result"));
        model.Graph.Output.Add(Tensor("result", 1, 7, 3));
        var input = new[] { Input("labels", new long[] { long.MinValue, -3, -1, 0, 2, 3, long.MaxValue }, 7) };
        byte[] source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, 1 << 22, 1 << 20, default);
        admission.Verify(input, default);
        Assert.Equal(model.ToByteArray(), source);
        var executable = ModelProto.Parser.ParseFrom(admission.Executable);
        Assert.Equal(version < 11, executable.Graph.Node.Any(n => n.OpType == "Where"));
        Assert.Same(executable, PortableKernels.Lower(executable, default));
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(admission.Executable, options);
        using var output = session.Run(input);
        float wrapped = version < 11 ? -2 : 7;
        float[] expected = [-2, -2, -2, wrapped, -2, -2, -2, -2, wrapped,
            7, -2, -2, -2, -2, 7, -2, -2, -2, -2, -2, -2];
        Assert.Equal(expected, output.Single().AsTensor<float>().ToArray());
    }
}
