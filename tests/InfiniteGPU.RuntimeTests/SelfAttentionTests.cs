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

public sealed class SelfAttentionTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public void SelfAttentionFusesProjectedOutputsAndChargesHiddenContext(bool average, bool context, bool weights)
    {
        TensorSpec[] inputs = [Fp(1, 2, 2), Fp(6, 2), Fp(6), Fp(2, 2), Fp(2)];
        byte[][] data = [Bytes(1, 2, 3, 4), Bytes(0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1),
            Bytes(0, 0, 0, 0, 0, 0), Bytes(1, 0, 0, 1), Bytes(1, -1)];
        var schema = AtenOperations.Resolve("_native_multi_head_attention", "")!;
        var args = new AtenArguments(new AtenInteger("embed_dim", 2), new AtenInteger("num_head", 2),
            new AtenFlag("average_attn_weights", average));
        List<RegionStep> steps = [];
        List<byte[]> expected = [];
        if (context) Add(0, Bytes(3, 2, 3, 2));
        if (weights) Add(1, Bytes([.. Enumerable.Repeat(.5f, average ? 4 : 8)]));
        Region Build(long budget) => new(inputs, steps, [.. Enumerable.Range(5, steps.Count)], budget);
        int limit = 112 + 452 + (context ? 104 : 0) + (weights ? average ? 56 : 32 : 0);
        var program = Build(limit);
        Assert.Equal(limit, program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(limit - 1));
        Assert.Equal(weights && context, program.SharesSelfAttention(1));
        var work = RegionWork.Estimate(program, out var arithmetic);
        Assert.Equal(context ? 64 : 48, arithmetic.MatMul);
        Assert.Equal(72, arithmetic.Attention);
        Assert.True(arithmetic.Fits(work));
        var graph = RegionModel.Compile(program, default);
        var nodes = ModelProto.Parser.ParseFrom(graph).Graph.Node;
        var attention = Assert.Single(nodes, n => n.OpType == "Attention");
        Assert.Equal(1f, Assert.Single(attention.Attribute, a => a.Name == "scale").F);
        Assert.Equal(context ? 2 : 1, nodes.Count(n => n.OpType == "MatMul"));
        Assert.Equal(weights && average ? 1 : 0, nodes.Count(n => n.OpType == "ReduceMean"));
        PortableRoundTrip.Check(program, graph);
        var result = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(program, data, default, default).Tensors;
        for (int i = 0; i < expected.Count; ++i) Assert.Equal(expected[i], result[i]);
        if (steps.Count == 1) StrictGpuOracle.VerifyIfRequested(log, program, data, expected);

        void Add(int port, byte[] result)
        {
            int[] slots = [0, 0, 0, 1, 2, 3, 4];
            var op = AtenOperations.BindCall(schema, slots.Select(id => inputs[id]).ToArray(), args, output: port);
            Assert.IsType<ProjectedSelfAttention>(op.Operation);
            steps.Add(new(op.Operation, [.. slots]));
            expected.Add(result);
        }
    }

    [Fact]
    public void RequiresASharedInputUnmaskedDenseAttentionAndARealWeightsTensor()
    {
        TensorSpec[] ports = [Fp(1, 2, 2), Fp(1, 2, 2), Fp(1, 2, 2), Fp(6, 2), Fp(6), Fp(2, 2), Fp(2)];
        var schema = AtenOperations.Resolve("_native_multi_head_attention", "")!;
        AtenArguments Args(params AtenArgument[] extra) =>
            new([new AtenInteger("embed_dim", 2), new AtenInteger("num_head", 2), .. extra]);
        var descriptor = Assert.IsType<ProjectedSelfAttention>(AtenOperations.Bind(schema, ports, Args()));
        Assert.Throws<NotSupportedException>(() => new Region(ports, [new(descriptor, [0, 1, 2, 3, 4, 5, 6])], [7], 4096));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, [.. ports, Fp(2, 2)], Args()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, ports, Args(new AtenInteger("mask_type", 0))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, ports, Args(new AtenFlag("need_weights", false))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [.. ports[..6], Fp(1)], Args()));
        Assert.Throws<InvalidDataException>(() => new ProjectedSelfAttention(4, 3));
    }

    private static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
