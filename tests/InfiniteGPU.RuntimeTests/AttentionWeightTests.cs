using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class AttentionWeightTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void PairedWeightsShareAttentionAndStandaloneWeightsHaveAPrivateContext(bool masked, bool causal)
    {
        TensorSpec[] inputs = [Fp(1, 1, 2, 1), Fp(1, 1, 2, 1), Fp(1, 1, 2, 1)];
        byte[][] data = [Bytes(0, 0), Bytes(0, 0), Bytes(2, 6)];
        if (masked)
        {
            inputs = [.. inputs, Fp(2, 2)];
            data = [.. data, Bytes(0, 0, float.NegativeInfinity, float.NegativeInfinity)];
        }
        var source = AtenOperations.Resolve("_scaled_dot_product_attention_math", "")!;
        var args = new AtenArguments(new AtenFlag("is_causal", causal));
        var context = Assert.IsType<Attention>(AtenOperations.BindCall(source, inputs, args, output: 0).Operation);
        var probabilities = Assert.IsType<Attention>(AtenOperations.BindCall(source, inputs, args, output: 1).Operation);
        Assert.Equal(context.Weights(), probabilities);
        int n = inputs.Length;
        RegionStep Step(Attention op) => new(op, [.. Enumerable.Range(0, n)]);
        Region Pair(long budget) => new(inputs, [Step(context), Step(probabilities)], [n, n + 1], budget);
        var layout = AttentionLayout.Resolve(context, inputs);
        long baseBytes = inputs.Sum(t => t.Bytes) + layout.Workspace(context) + 8 + 16;
        long budget = baseBytes + (masked || causal ? 16 : 0);
        var pair = Pair(budget);
        Assert.Equal(budget, pair.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Pair(budget - 1));
        Assert.True(pair.IsPairedAttention(1));
        Assert.Equal(layout.Work(context), RegionWork.Estimate(pair, out var work));
        Assert.Equal(layout.Work(context), work.Attention);
        var graph = RegionModel.Compile(pair, default);
        var fused = Assert.Single(ModelProto.Parser.ParseFrom(graph).Graph.Node, node => node.OpType == "Attention");
        Assert.Equal(4, fused.Output.Count);
        Assert.Equal(3, fused.Attribute.Single(x => x.Name == "qk_matmul_output_mode").I);
        PortableRoundTrip.Check(pair, graph);
        var cpu = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        var result = cpu.Execute(pair, data, default, default).Tensors;
        var expectedContext = causal ? Bytes(2, 4) : Bytes(4, masked ? 0 : 4);
        var expectedWeights = causal ? Bytes(1, 0, .5f, .5f) :
            masked ? Bytes(.5f, .5f, 0, 0) : Bytes(.5f, .5f, .5f, .5f);
        Assert.Equal(expectedContext, result[0]);
        Assert.Equal(expectedWeights, result[1]);
        var standalone = new Region(inputs, [Step(probabilities)], [n], budget);
        Assert.Equal(budget, standalone.TensorBytes);
        Assert.Equal(expectedWeights, Assert.Single(cpu.Execute(standalone, data, default, default).Tensors));
        Assert.Equal(RegionWork.Estimate(pair), RegionWork.Estimate(standalone));
        StrictGpuOracle.VerifyIfRequested(log, standalone, data, [expectedWeights]);
    }

    [Fact]
    public void IncompatibleArgumentsOrInputsNeverShareTheFusedNode()
    {
        TensorSpec[] inputs = [Fp(1, 1, 2, 1), Fp(1, 1, 2, 1), Fp(1, 1, 2, 1)];
        var context = new Attention();
        foreach (bool otherSlots in new[] { false, true })
        {
            RegionStep second = otherSlots ? new(context.Weights(), [1, 0, 2]) :
                new(new Attention(scale: .25f).Weights(), [0, 1, 2]);
            var pair = new Region(inputs, [new(context, [0, 1, 2]), second], [3, 4], 2048);
            Assert.False(pair.IsPairedAttention(1));
            Assert.Equal(2, ModelProto.Parser.ParseFrom(RegionModel.Compile(pair, default))
                .Graph.Node.Count(n => n.OpType == "Attention"));
        }
        var source = AtenOperations.Resolve("_scaled_dot_product_attention_math", "")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(source, inputs, new(new AtenNumber("dropout_p", .5))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(source,
            [.. inputs, new(ScalarType.Bool, [2, 2])], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(source,
            [.. inputs, Fp(2, 2), Fp(2, 2)], new()));
        Assert.Throws<NotSupportedException>(() => new Attention(hasPast: true).Weights());
        Assert.Throws<NotSupportedException>(() => new Attention(queryHeads: 4, keyHeads: 2).Weights());
    }

    private static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
