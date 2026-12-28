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

public sealed class BatchStatisticsTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(false, 324, 0, 1, 2)]
    [InlineData(false, 300, 0)]
    [InlineData(false, 80, 1)]
    [InlineData(false, 180, 2)]
    [InlineData(false, 188, 1, 2)]
    [InlineData(false, 316, 0, 2)]
    [InlineData(true, 472, 0, 1, 2)]
    [InlineData(true, 424, 0)]
    [InlineData(true, 248, 1)]
    [InlineData(true, 112, 2)]
    [InlineData(true, 256, 1, 2)]
    [InlineData(true, 432, 0, 2)]
    public void AdjacentPortsShareStatisticsOnlyWhenAvailable(bool backward, int bytes, params int[] ports)
    {
        var schema = AtenOperations.Resolve(backward ? "native_batch_norm_backward" : "native_batch_norm", "")!;
        TensorSpec[] inputs = backward ? [Batch, Batch, Vector, Vector, Vector] : [Batch, Vector, Vector];
        var steps = ports.Select(port => new RegionStep(
            AtenOperations.BindCall(schema, inputs, backward ? Backward() : Forward(), output: port).Operation,
            [.. Enumerable.Range(0, inputs.Length)])).ToArray();
        Region Build(long budget) => new(inputs, steps, [.. Enumerable.Range(inputs.Length, steps.Length)], budget);
        var region = Build(bytes);
        Assert.Equal(bytes, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        Assert.False(region.SharesNormalization(0));
        for (int i = 1; i < ports.Length; ++i) Assert.True(region.SharesNormalization(i));
        var graph = RegionModel.Compile(region, default);
        var nodes = ModelProto.Parser.ParseFrom(graph).Graph.Node;
        if (backward) Assert.DoesNotContain(nodes, n => n.OpType == "Sqrt");
        else Assert.Equal(ports.Contains(0) || ports.Contains(2) ? 2 : 1, nodes.Count(n => n.OpType == "ReduceMean"));
        PortableRoundTrip.Check(region, graph);
        var x = Raw(0, 2, -4, -2, 0, 2, -4, -2);
        var weight = Raw(2, 4);
        var mean = Raw(1, -3);
        var inverse = Raw(.5f, .5f);
        byte[][] data = backward
            ? [Raw(1, 3, 2, 4, 5, 7, 6, 8), x, weight, mean, inverse]
            : [x, weight, Raw(1, -1)];
        byte[][] expected = backward
            ? [Raw(-2.75f, -1.25f, -5.5f, -2.5f, 1.25f, 2.75f, 2.5f, 5.5f), Raw(2, 2), Raw(16, 20)]
            : [Raw(0, 2, -3, 1, 0, 2, -3, 1), mean, inverse];
        var actual = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, data, default, default).Tensors;
        for (int i = 0; i < ports.Length; ++i) Assert.Equal(expected[ports[i]], actual[i]);
        if (ports.Length == 1) StrictGpuOracle.VerifyIfRequested(log, region, data, [expected[ports[0]]]);
    }

    [Theory]
    [InlineData(2L, 2L)]
    [InlineData(2L, 2L, 1L, 1L)]
    [InlineData(1L, 2L, 2L, 1L, 1L)]
    public void ReductionRetainsOnlyTheChannelAxis(params long[] shape)
    {
        var input = new TensorSpec(ScalarType.Float32, shape);
        var schema = AtenOperations.Resolve("_native_batch_norm_legit", "no_stats")!;
        var projection = AtenOperations.BindCall(schema, [input, Vector, Vector], Forward(), output: 1).Operation;
        var region = new Region([input, Vector, Vector], [new(projection, [0, 1, 2])], [3], 512);
        byte[][] data = [Raw(1, 5, 3, 11), Raw(0, 0), Raw(0, 0)];
        var actual = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, data, default, default).Tensors;
        Assert.Equal(shape[0] == 1 ? Raw(3, 7) : Raw(2, 8), actual[0]);
    }

    [Fact]
    public void RejectsRunningStateAndInconsistentGeometry()
    {
        // The two stateful forms may be rewritten only after FX proves the
        // running statistics and any output buffers are private.
        TensorSpec[] training = [Batch, Vector, Vector, Vector, Vector];
        var pure = AtenOperations.Resolve("_native_batch_norm_legit_functional", "")!;
        foreach (var overload in new[] { "", "out" })
        {
            var stateful = AtenOperations.Resolve("_native_batch_norm_legit", overload)!;
            Assert.Equal(OperationKind.BatchNormalization, AtenOperations.Kind(stateful));
            Assert.Same(pure, AtenOperations.FunctionalEquivalent(stateful));
            TensorSpec[] arguments = overload == "" ? training : [.. training, Batch, Vector, Vector];
            Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(stateful, arguments, Forward()));
        }
        foreach (int port in new[] { 3, 4 })
            Assert.Equal(new BatchStatistics(false, port, 3, .125f),
                AtenOperations.BindCall(pure, training, Forward(), output: port).Operation);
        var forward = AtenOperations.Resolve("native_batch_norm", "")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(forward, [Batch, Vector, Vector, Vector, Vector], Forward()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(forward, [Batch, Vector, Vector], Forward(false)));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(forward, [Batch, Vector], Forward()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(forward, [Vector, Vector, Vector], Forward()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(forward,
            [new(ScalarType.Float32, [1, 2]), Vector, Vector], Forward()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(forward, [Batch, Batch, Vector], Forward()));
        var backward = AtenOperations.Resolve("native_batch_norm_backward", "")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(backward,
            [Batch, Batch, Vector, Vector, Vector], Backward(false)));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(backward,
            [Batch, Batch, Vector, Vector, Vector], Backward(mask: 0)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(backward,
            [Batch, Vector, Vector, Vector, Vector], Backward()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(backward,
            [Batch, Batch, Vector, Vector, Batch], Backward()));
        Assert.Throws<InvalidDataException>(() => new BatchStatistics(false, 3, 1));
        Assert.Throws<InvalidDataException>(() => new BatchStatistics(true, 0, float.NaN));
    }

    private static AtenArguments Forward(bool train = true) => new(new AtenFlag("training", train),
        new AtenNumber("momentum", .125), new AtenNumber("eps", 3));
    private static AtenArguments Backward(bool train = true, long mask = 1) => new(new AtenFlag("train", train),
        new AtenNumber("eps", 3), new AtenIntegers("output_mask", [1, mask, 1]));
    private static TensorSpec Batch => new(ScalarType.Float32, [2, 2, 2]);
    private static TensorSpec Vector => new(ScalarType.Float32, [2]);
    private static byte[] Raw(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
