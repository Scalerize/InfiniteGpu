using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;
using static InfiniteGPU.PartitionTests.QuantizedFixture;

namespace InfiniteGPU.PartitionTests;

public sealed partial class QuantizedProjectionTests
{
    private static CompiledOnnxStage[] Compile(QuantizedFixture fixture, int ranks, int batches = 1, long memory = 64L << 20) =>
        Compiler.CompileSource(fixture.Model.ToByteArray(), fixture.Inputs, 0, null, ranks, default, batches,
            Enumerable.Repeat(new StageCapacityDto(memory, 1L << 30), 4).ToArray(),
            new OnnxCompilationDto(32 << 20, 32) { MaxStageRuns = 32 },
            tensorParallel: ranks > 1, canReplicateInputs: true).ToArray();

    [Theory]
    [InlineData(false, 1, 2, false, false)]
    [InlineData(false, 1, 3, true, false)]
    [InlineData(false, 1, 4, true, true)]
    [InlineData(true, 1, 4, false, false)]
    [InlineData(true, 1, 3, true, false)]
    [InlineData(true, 1, 2, true, true)]
    [InlineData(true, 5, 2, false, false)]
    [InlineData(true, 5, 3, true, false)]
    [InlineData(true, 5, 4, true, true)]
    public void ReassembleExactBytesAndPreserveCompleteChannels(bool image, int groups, int ranks,
        bool perChannel, bool live)
    {
        const int batches = 3;
        int channels = groups == 1 ? 5 : 2 * groups;
        var sample = Create(image, groups, channels, perChannel, live);
        var original = sample.Model.ToByteArray();
        var expected = Inference.Run(original, sample.Inputs)["y"].AsTensor<byte>().ToArray();
        Assert.True(expected.Distinct().Count() > 5);
        var plan = Compile(sample, ranks, batches);
        Assert.Equal(original, sample.Model.ToByteArray());
        var programs = plan.Select(s => ModelProto.Parser.ParseFrom(s.ModelBytes).Graph).ToArray();
        Assert.Equal(ranks + 1, plan.Length);
        Assert.Equal(Enumerable.Range(0, ranks), plan[^1].PredecessorIndices);
        var join = Assert.Single(programs[^1].Node);
        Assert.Equal("Concat", join.OpType);
        Assert.Equal(image ? 1 : 2, join.Attribute.Single(a => a.Name == "axis").I);
        int start = 0;
        foreach (var graph in programs[..ranks])
        {
            var operation = Assert.Single(graph.Node, op => op.OpType.StartsWith("QLinear", StringComparison.Ordinal));
            var weights = graph.Initializer.Single(t => t.Name == operation.Input[3]);
            int width = (int)weights.Dims[image ? 0 : 1];
            Assert.InRange(width, 1, channels - start);
            if (groups > 1)
            {
                Assert.Equal(0, width % 2);
                Assert.Equal(width / 2, operation.Attribute.Single(a => a.Name == "group").I);
            }
            if (perChannel && !live)
                foreach (int slot in image ? new[] { 4, 5, 8 } : new[] { 4, 5 })
                {
                    var all = sample.Model.Graph.Initializer.Single(t => t.Name == sample.Model.Graph.Node[0].Input[slot]);
                    var sliced = graph.Initializer.Single(t => t.Name == operation.Input[slot]);
                    int stride = all.RawData.Length / channels;
                    Assert.Equal(width, Assert.Single(sliced.Dims));
                    Assert.True(all.RawData.Span.Slice(start * stride, width * stride).SequenceEqual(sliced.RawData.Span));
                }
            start += width;
        }
        Assert.Equal(channels, start);

        var results = new List<byte>();
        for (int i = 0; i < batches; i++)
        {
            var feeds = InferenceTensors.Slice(sample.Inputs, i, batches, plan[0].SliceInputNames).ToArray();
            Assert.Equal(i == 0 ? 1 : 2, feeds[0].AsTensor<byte>().Dimensions[0]);
            for (int j = 1; j < feeds.Length; j++) Assert.Same(sample.Inputs[j], feeds[j]);
            var actual = Inference.Compare(original, plan, feeds)["y"];
            results.AddRange(actual.AsTensor<byte>());
        }
        Assert.Equal(expected, results);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullOperationCanExceedBudgetWhileAFeasibleChannelPlanFits(bool image)
    {
        var sample = Create(image, 1, 97, true, false, 375);
        var whole = Assert.Single(Compile(sample, 1));
        var split = Compile(sample, 3);
        long limit = split.Max(stage => stage.EstimatedMemoryBytes);
        Assert.True(whole.EstimatedMemoryBytes > limit);
        var automatic = Compile(sample, 0, memory: limit);
        Assert.All(automatic, stage => Assert.True(stage.EstimatedMemoryBytes <= limit));
        Inference.Compare(sample.Model.ToByteArray(), automatic, sample.Inputs);
        Assert.Throws<NotSupportedException>(() => Compile(sample, 3, memory: limit / 8));
    }

    [Theory]
    [InlineData("live")]
    [InlineData("unknown")]
    [InlineData("row-scale")]
    [InlineData("unequal-scales")]
    [InlineData("one-column")]
    [InlineData("groups")]
    public void RejectsUnsupportedContractsBeforeDelivery(string variant)
    {
        var sample = variant == "groups" ? Create(true, 2, 6, true, false) :
            Create(false, 1, variant == "one-column" ? 1 : 5, true, false);
        var graph = sample.Model.Graph;
        var node = graph.Node.Single();
        switch (variant)
        {
            case "live":
                var w = graph.Initializer.Single(t => t.Name == "weight");
                graph.Initializer.Remove(w);
                graph.Input.Add(Tensor("weight", 2, 17, 5));
                sample = sample with { Inputs = [.. sample.Inputs, Input("weight", w.RawData.ToByteArray(), 17, 5)] };
                break;
            case "unknown":
                node.Attribute.Add(new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "k", I = 17 });
                break;
            case "row-scale": node.Input[1] = "scales"; break;
            case "unequal-scales": node.Input[5] = "xzero"; break;
        }
        Assert.Throws<NotSupportedException>(() => Compile(sample, 3));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void SignedWeightsUseTheSameRoundingAsTheOriginalCpuKernel(bool image, bool signedInput)
    {
        var sample = Signed(image, signedInput, true, signedInput);
        var original = sample.Model.ToByteArray();
        var plan = Compile(sample, 3, 3);
        for (int i = 0; i < 3; i++)
            Inference.Compare(original, plan, InferenceTensors.Slice(sample.Inputs, i, 3).ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectsUnsupportedActivationAndWeightSignsBeforeDispatch(bool image)
    {
        foreach (var (input, weight, output) in new[]
                 {
                     (false, false, true), (true, false, false), (true, false, true),
                     (true, true, false), (false, true, true)
                 })
            Assert.Throws<NotSupportedException>(() => Compile(Signed(image, input, weight, output), 3));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PerColumnCentersAreValidForMatricesOnly(bool live)
    {
        byte[] centers = [109, 117, 129, 133];
        foreach (bool image in new[] { false, true })
        {
            var sample = Create(image, 1, centers.Length, true, live);
            if (live)
            {
                int port = Array.FindIndex(sample.Inputs, t => t.Name == "zeros");
                sample.Inputs[port] = Input("zeros", centers, centers.Length);
            }
            else
                sample.Model.Graph.Initializer.Single(t => t.Name == "zeros").RawData = ByteString.CopyFrom(centers);

            // One channel per rank would conceal an invalid convolution.
            if (image)
                Assert.Throws<NotSupportedException>(() => Compile(sample, centers.Length));
            else
                Inference.Compare(sample.Model.ToByteArray(), Compile(sample, centers.Length), sample.Inputs);
        }
    }

    [Fact]
    public void CenterProofIsBoundedAndDoesNotIntroduceShapeConstants()
    {
        int maximum = TensorLayout.MaxMetadataVectorBytes;
        var inputs = TensorLayout.ReadInputs([
            Input("uniform", new sbyte[maximum], maximum),
            Input("different", new byte[] { 1, 1, 2 }, 3),
            Input("large", new byte[maximum + 1], maximum + 1)
        ]);
        Assert.True(inputs["uniform"].UniformByteVector);
        Assert.False(inputs["different"].UniformByteVector);
        Assert.False(inputs["large"].UniformByteVector);
        Assert.All(inputs.Values, value => Assert.Null(value.Integers));
    }
}
