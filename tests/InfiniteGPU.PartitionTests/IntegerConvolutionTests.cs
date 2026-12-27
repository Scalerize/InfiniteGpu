using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class IntegerConvolutionTests
{
    [Theory]
    [InlineData(1, false, false, true, 10)]
    [InlineData(2, false, false, false, 17)]
    [InlineData(3, false, false, true, 22)]
    [InlineData(1, true, false, true, 17)]
    [InlineData(2, false, true, false, 13)]
    [InlineData(2, true, true, true, 22)]
    public void IndependentProductsUseEachFiltersActualCenter(int groups, bool signedX, bool signedW, bool centerX, int opset)
    {
        var fixture = QuantizedFixture.Integer(groups, signedX, signedW, centerX);
        var model = fixture.Model;
        model.OpsetImport[0].Version = opset;
        var graph = model.Graph;
        var filters = graph.Initializer.Single(t => t.Name == "weight");
        int channels = (int)filters.Dims[0];
        var z = graph.Initializer.Single(t => t.Name == "zeros");
        z.Dims.Add(channels);
        z.RawData = ByteString.CopyFrom(Enumerable.Range(0, channels)
            .Select(i => unchecked((byte)((signedW ? 0 : 128) + 2 * i - 3))).ToArray());
        var source = model.ToByteArray();
        const int budget = 1 << 20;
        var admission = new ExecutionAdmission(source, budget, budget, default);
        var peak = admission.Verify(fixture.Inputs, default);
        var expanded = ModelProto.Parser.ParseFrom(admission.Executable);
        Assert.Equal(2, expanded.Graph.Node.Count(n => n.OpType == "ConvInteger"));
        Assert.All(expanded.Graph.Node.Where(n => n.OpType == "ConvInteger"), n => Assert.InRange(n.Input.Count, 2, 3));
        Assert.Same(expanded, PortableKernels.Lower(expanded, default));
        Assert.Equal(source, model.ToByteArray());
        Assert.Throws<InsufficientMemoryException>(() =>
            new ExecutionAdmission(source, peak - 1, budget, default).Verify(fixture.Inputs, default));
        var result = Inference.Run(admission.Executable, fixture.Inputs)["y"];
        admission.VerifyOutputs([InferenceTensors.Copy(result, budget)]);
        var values = result.AsTensor<int>();
        Assert.Equal([5, channels, 3, 5], values.Dimensions.ToArray());
        int zero = centerX && !signedX ? 128 : 0;
        var x = fixture.Inputs.Single();
        for (int batch = 0; batch < 5; batch++)
        for (int m = 0; m < channels; m++)
        for (int h = 0; h < 3; h++)
        for (int w = 0; w < 5; w++)
        {
            int expected = 0;
            for (int c = 0; c < 3; c++)
            for (int i = 0; i < 3; i++)
            for (int j = 0; j < 2; j++)
            {
                int start = m / (channels / groups) * 3;
                int index = ((batch * groups * 3 + start + c) * 5 + h + i) * 6 + w + j;
                int value = signedX ? x.AsTensor<sbyte>().GetValue(index) : x.AsTensor<byte>().GetValue(index);
                int weight = ((m * 3 + c) * 3 + i) * 2 + j;
                int W(byte b) => signedW ? unchecked((sbyte)b) : b;
                expected += (value - zero) * (W(filters.RawData[weight]) - W(z.RawData[m]));
            }
            Assert.Equal(expected, values[batch, m, h, w]);
        }
        var stages = Compiler.Compile(source, fixture.Inputs, budget, 2, microBatchCount: 2);
        Assert.Equal(2, stages.Count);
        for (int i = 0; i < 2; i++)
            Inference.Compare(admission.Executable, stages, InferenceTensors.Slice(fixture.Inputs, i, 2).ToArray());
    }

    [Fact]
    public void ScalarAndMismatchedCenterVectorsDoNotEnterThePerChannelPath()
    {
        var fixture = QuantizedFixture.Integer(1, false, false);
        var model = fixture.Model;
        Assert.Same(model, PortableKernels.Lower(model, default));
        var z = model.Graph.Initializer.Single(t => t.Name == "zeros");
        z.Dims.Add(2);
        z.RawData = ByteString.CopyFrom(new byte[] { 1, 2 });
        Assert.Throws<InvalidDataException>(() => PortableKernels.Lower(model, default));
    }
}
