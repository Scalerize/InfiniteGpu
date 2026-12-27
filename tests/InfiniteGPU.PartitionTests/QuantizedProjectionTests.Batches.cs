using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed partial class QuantizedProjectionTests
{
    [Theory]
    [InlineData("vector", 0)]
    [InlineData("batch", 3)]
    [InlineData("column-scale", 2)]
    [InlineData("batch-scale", 3)]
    public void MatrixBandsPreservePromotedRanksAndAllParameterBanks(string layout, int target)
    {
        var sample = QuantizedFixture.Matrix(layout);
        var original = sample.Model.ToByteArray();
        int batches = layout == "vector" ? 1 : 3;
        var plan = Compile(sample, 3, batches);
        Assert.Equal(4, plan.Length);
        var programs = plan.Select(s => ModelProto.Parser.ParseFrom(s.ModelBytes).Graph).ToArray();
        var join = Assert.Single(programs[^1].Node);
        Assert.Equal("Concat", join.OpType);
        Assert.Equal(target, join.Attribute.Single(a => a.Name == "axis").I);
        int total = 0;
        foreach (var graph in programs[..3])
        {
            var op = Assert.Single(graph.Node);
            Assert.Equal("QLinearMatMul", op.OpType);
            var weight = graph.Initializer.Single(i => i.Name == op.Input[3]);
            total += (int)weight.Dims[^1];
            if (!layout.EndsWith("scale", StringComparison.Ordinal)) continue;
            foreach (int slot in new[] { 4, 5 })
            {
                var metadata = graph.Initializer.Single(i => i.Name == op.Input[slot]);
                Assert.Equal(weight.Dims.Take(weight.Dims.Count - 2), metadata.Dims.Take(metadata.Dims.Count - 2));
                Assert.Equal(1, metadata.Dims[^2]);
                Assert.Equal(weight.Dims[^1], metadata.Dims[^1]);
            }
        }
        Assert.Equal(5, total);
        var actual = new List<byte>();
        for (int i = 0; i < batches; i++)
        {
            var feeds = batches == 1 ? sample.Inputs : InferenceTensors.Slice(sample.Inputs, i, batches).ToArray();
            actual.AddRange(Inference.Compare(original, plan, feeds)["y"].AsTensor<byte>());
        }
        Assert.Equal(Inference.Run(original, sample.Inputs)["y"].AsTensor<byte>().ToArray(), actual);
    }

    [Fact]
    public void ASharedBankAsWideAsTheBatchMustNotRestartAtEveryRow()
    {
        var sample = QuantizedFixture.Matrix("coincident");
        Inference.Compare(sample.Model.ToByteArray(), Compile(sample, 2), sample.Inputs);
        Assert.Throws<NotSupportedException>(() => Compile(sample, 2, 5));
    }

    [Theory]
    [InlineData("scales")]
    [InlineData("zeros")]
    public void InvalidQuantizationAxisCannotMasqueradeAsAColumn(string port)
    {
        var sample = QuantizedFixture.Matrix("batch-scale");
        var value = sample.Model.Graph.Initializer.Single(t => t.Name == port);
        value.Dims[0] = 1;
        value.Dims[1] = 2;
        Assert.Throws<NotSupportedException>(() => Compile(sample, 3));
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(1, false, true)]
    [InlineData(1, true, true)]
    [InlineData(5, false, false)]
    [InlineData(5, true, false)]
    [InlineData(5, false, true)]
    [InlineData(5, true, true)]
    public void IntegerConvolutionKeepsTheOriginalAccumulator(int groups, bool signedInput, bool signedWeights)
    {
        var sample = QuantizedFixture.Integer(groups, signedInput, signedWeights);
        var original = sample.Model.ToByteArray();
        var plan = Compile(sample, 3, 3);
        Assert.Equal(4, plan.Length);
        // The default reference package is older than the shipped desktop.
        // Confirm its limitation explicitly. Protocol 5 selects ORT 1.24.4.
        if ((signedInput || signedWeights) && OrtEnv.Instance().GetVersionString().StartsWith("1.23.", StringComparison.Ordinal))
        {
            Assert.Throws<OnnxRuntimeException>(() => Inference.Run(original, sample.Inputs));
            return;
        }

        var expected = Inference.Run(original, sample.Inputs)["y"].AsTensor<int>().ToArray();
        var actual = new List<int>();
        for (int i = 0; i < 3; i++)
        {
            var feeds = InferenceTensors.Slice(sample.Inputs, i, 3).ToArray();
            actual.AddRange(Inference.Compare(original, plan, feeds)["y"].AsTensor<int>());
        }
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void IntegerConvolutionPreservesOmittedZeroPoints(bool x, bool w)
    {
        var sample = QuantizedFixture.Integer(5, false, false, x, w);
        Inference.Compare(sample.Model.ToByteArray(), Compile(sample, 3), sample.Inputs);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void RepeatedPerChannelCentersMatchTheScalarAcrossTensorProjections(int groups)
    {
        var sample = QuantizedFixture.Integer(groups, false, false);
        var original = sample.Model.ToByteArray();
        var center = sample.Model.Graph.Initializer.Single(t => t.Name == "zeros");
        int channels = checked((int)sample.Model.Graph.Initializer.Single(t => t.Name == "weight").Dims[0]);
        center.Dims.Add(channels);
        center.RawData = ByteString.CopyFrom(Enumerable.Repeat(center.RawData[0], channels).ToArray());
        var plan = Compile(sample, 3, 3);
        Assert.True(plan.Length >= 4);
        for (int i = 0; i < 3; i++)
            Inference.Compare(original, plan, InferenceTensors.Slice(sample.Inputs, i, 3).ToArray());
    }
}
