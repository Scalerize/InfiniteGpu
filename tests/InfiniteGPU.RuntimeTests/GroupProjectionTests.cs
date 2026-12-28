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

public sealed class GroupProjectionTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(false, 208, 0, 1, 2)]
    [InlineData(false, 72, 1)]
    [InlineData(false, 108, 2)]
    [InlineData(false, 112, 1, 2)]
    [InlineData(false, 204, 0, 2)]
    [InlineData(true, 336, 0, 1, 2)]
    [InlineData(true, 248, 0)]
    [InlineData(true, 176, 1)]
    [InlineData(true, 56, 2)]
    [InlineData(true, 200, 1, 2)]
    public void OrderedSubsetsShareIntermediatesAndPreserveSavedStatistics(bool reverse, int bytes, params int[] ports)
    {
        var schema = AtenOperations.Resolve(reverse ? "native_group_norm_backward" : "native_group_norm", "")!;
        TensorSpec[] inputs = reverse ? [X, X, Stats, Stats, Weight] : [X, Weight, Weight];
        var args = Args(reverse ? new AtenIntegers("output_mask", [1, 1, 1]) : new AtenNumber("eps", 3));
        var steps = ports.Select(port => new RegionStep(
            AtenOperations.BindCall(schema, inputs, args, output: port).Operation, [.. Enumerable.Range(0, inputs.Length)])).ToArray();
        Region Build(long budget) => new(inputs, steps, [.. Enumerable.Range(inputs.Length, steps.Length)], budget);
        var region = Build(bytes);
        Assert.Equal(bytes, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        Assert.False(region.SharesNormalization(0));
        for (int i = 1; i < ports.Length; ++i) Assert.True(region.SharesNormalization(i));
        var graph = RegionModel.Compile(region, default);
        var nodes = ModelProto.Parser.ParseFrom(graph).Graph.Node;
        if (reverse) Assert.DoesNotContain(nodes, n => n.OpType == "Sqrt");
        else Assert.Equal(ports.Contains(0) || ports.Contains(2) ? 2 : 1, nodes.Count(n => n.OpType == "ReduceMean"));
        PortableRoundTrip.Check(region, graph);
        byte[][] data = reverse
            ? [Bytes(1, 2), Bytes(3, 1), Bytes(2), Bytes(.5f), Bytes(2, -1)]
            : [Bytes(3, 1), Bytes(2, -1), Bytes(1, 1)];
        byte[][] expected = reverse
            ? [Bytes(.75f, -.75f), Bytes(.5f, -1), Bytes(1, 2)]
            : [Bytes(2, 1.5f), Bytes(2), Bytes(.5f)];
        var actual = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, data, default, default).Tensors;
        for (int i = 0; i < ports.Length; ++i) Assert.Equal(expected[ports[i]], actual[i]);
        if (ports.Length == 1) StrictGpuOracle.VerifyIfRequested(log, region, data, [expected[ports[0]]]);
    }

    [Fact]
    public void MaskGeometryAndOptionalAffineParametersAreCheckedBeforeAllocation()
    {
        var direct = AtenOperations.Resolve("native_group_norm", "")!;
        var epsilon = new AtenNumber("eps", .2f);
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(direct, [X, Weight], Args(epsilon)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(direct, [X, Weight, Weight], Args(epsilon, spatial: 2)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(direct, [X, Weight, Weight], Args(epsilon, groups: 3)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(direct, [X, Weight, Stats], Args(epsilon)));
        var adjoint = AtenOperations.Resolve("native_group_norm_backward", "")!;
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(adjoint, [X, X, Stats, Stats, Weight],
            Args(new AtenIntegers("output_mask", [1, 0, 1]))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(adjoint, [X, X, Stats, X, Weight],
            Args(new AtenIntegers("output_mask", [1, 1, 1]))));
    }

    private static AtenArguments Args(AtenArgument extra, int spatial = 1, int groups = 1) =>
        new(new AtenInteger("N", 1), new AtenInteger("C", 2),
            new AtenInteger("HxW", spatial), new AtenInteger("group", groups), extra);
    private static TensorSpec X => new(ScalarType.Float32, [1, 2, 1]);
    private static TensorSpec Stats => new(ScalarType.Float32, [1, 1]);
    private static TensorSpec Weight => new(ScalarType.Float32, [2]);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
