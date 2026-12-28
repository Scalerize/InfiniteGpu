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

public sealed class PackedAttentionTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(0, 1, 2)]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void PackedQkvProjectionSharesBiasAndReshapeAndScalesOnlyQueries(params int[] ports)
    {
        TensorSpec[] inputs = [Fp(1, 2, 12), Fp(12)];
        byte[][] data = [Bytes([.. Enumerable.Range(0, 24).Select(i => (float)i)]), Bytes([.. Enumerable.Repeat(1f, 12)])];
        byte[][] expected =
        [
            Bytes(.5f, 1, 1.5f, 2, 6.5f, 7, 7.5f, 8),
            Bytes(5, 6, 7, 8, 17, 18, 19, 20),
            Bytes(9, 10, 11, 12, 21, 22, 23, 24)
        ];
        var source = AtenOperations.Resolve("_transform_bias_rescale_qkv", "")!;
        var args = new AtenArguments(new AtenInteger("num_heads", 1));
        RegionStep Step(int port)
        {
            var call = AtenOperations.BindCall(source, inputs, args, output: port);
            Assert.Equal(new PackedAttentionProjection(1, port), call.Operation);
            return new(call.Operation, [0, 1]);
        }
        Region Build(long budget) => new(inputs, [.. ports.Select(Step)], [.. Enumerable.Range(2, ports.Length)], budget);
        int limit = 144 + 232 + 72 * ports.Length + (ports.Contains(0) ? 36 : 0);
        var program = Build(limit);
        Assert.Equal(limit, program.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(limit - 1));
        Assert.Equal(24 + 16 * ports.Length + (ports.Contains(0) ? 8 : 0), RegionWork.Estimate(program));
        var graph = RegionModel.Compile(program, default);
        var nodes = ModelProto.Parser.ParseFrom(graph).Graph.Node;
        Assert.Single(nodes, n => n.OpType == "Add");
        Assert.Single(nodes, n => n.OpType == "Reshape");
        Assert.Equal(ports.Length, nodes.Count(n => n.OpType == "Gather"));
        Assert.Equal(ports.Contains(0) ? 1 : 0, nodes.Count(n => n.OpType == "Mul"));
        PortableRoundTrip.Check(program, graph);
        var actual = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(program, data, default, default).Tensors;
        for (int i = 0; i < ports.Length; ++i)
        {
            Assert.True(program.Values[2 + i].Matches(Fp(1, 1, 2, 4)));
            Assert.Equal(expected[ports[i]], actual[i]);
        }
        if (ports.Length == 1) StrictGpuOracle.VerifyIfRequested(log, program, data, [expected[ports[0]]]);
        if (ports.Length == 3) Assert.Throws<NotSupportedException>(() => RegionPlanner.SplitForPorts(program, 2, default));
    }

    [Fact]
    public void DoesNotFuseMixedHeadsAndRejectsPartialHeadsOrMismatchedBias()
    {
        TensorSpec[] inputs = [Fp(1, 2, 12), Fp(12)];
        var program = new Region(inputs, [new(new PackedAttentionProjection(2, 0), [0, 1]),
            new(new PackedAttentionProjection(4, 1), [0, 1])], [2, 3], 4096);
        Assert.False(program.SharesPackedAttention(1));
        Assert.Equal(2, ModelProto.Parser.ParseFrom(RegionModel.Compile(program, default))
            .Graph.Node.Count(n => n.OpType == "Add"));
        var schema = AtenOperations.Resolve("_transform_bias_rescale_qkv", "")!;
        AtenArguments Args(int heads) => new(new AtenInteger("num_heads", heads));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, inputs, Args(0)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, inputs, Args(3)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [inputs[0], Fp(4)], Args(2)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [Fp(2, 12), inputs[1]], Args(2)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.BindCall(schema, inputs, Args(1), output: 3));
    }

    private static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
