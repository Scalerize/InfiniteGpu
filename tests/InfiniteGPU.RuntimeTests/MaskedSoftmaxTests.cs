using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class MaskedSoftmaxTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(OperationKind.SafeSoftmax, 158)]
    [InlineData(OperationKind.MaskedSoftmax, 108)]
    [InlineData(OperationKind.MaskedSoftmaxGradient, 252)]
    public void FullMaskAndSafeSoftmaxRequireDifferentKernelsAndBudgets(OperationKind kind, int bytes)
    {
        var op = new MaskedNormalization(kind, -1);
        var scores = new TensorSpec(ScalarType.Float32, [2, 4]);
        var mask = new TensorSpec(ScalarType.Bool, [2, 4]);
        TensorSpec[] inputs = op.Safe ? [scores] : op.Gradient ? [scores, scores, mask] : [scores, mask];
        Region Build(long budget) => new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])],
            [inputs.Length], budget);
        var region = Build(bytes);
        Assert.Equal(bytes, region.TensorBytes);
        Assert.Equal(op.Safe ? 80 : 48, RegionWork.Estimate(region));
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        var graph = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, graph);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(graph, default));
        byte[] excluded = [0, 1, 0, 1, 1, 0, 1, 0];
        var probabilities = Bytes([.5f, 0, .5f, 0, 0, .5f, 0, .5f]);
        const float n = float.NegativeInfinity;
        byte[][] data = op.Safe ? [Bytes([1, n, 1, n, n, n, n, n])] :
            op.Gradient ? [Bytes([1, 2, 3, 4, 5, 6, 7, 8]), probabilities, excluded] :
            [Bytes([1, 6, 1, 7, 8, 2, 9, 2]), excluded];
        var expected = op.Safe ? Bytes([.5f, 0, .5f, 0, 0, 0, 0, 0]) :
            op.Gradient ? Bytes([-.5f, 0, .5f, 0, 0, -.5f, 0, .5f]) : probabilities;
        using var session = OrtRegionBackend.Cpu(1).Compile(region, default);
        Assert.Equal(expected, Assert.Single(session.Run(data, default)));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [expected]);
    }

    [Fact]
    public void OnlyTheExplicitDenseMaskContractIsAccepted()
    {
        var schema = AtenOperations.Resolve("_masked_softmax", "")!;
        var scores = new TensorSpec(ScalarType.Float32, [2, 4]);
        var mask = new TensorSpec(ScalarType.Bool, [2, 4]);
        var dim = new AtenInteger("dim", 1);
        var dense = new AtenInteger("mask_type", 2);
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, [scores, mask], new(dense)));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, [scores, mask], new(dim)));
        foreach (int type in new[] { -1, 0, 1, 3 })
            Assert.Throws<NotSupportedException>(() =>
                AtenOperations.Bind(schema, [scores, mask], new(dim, new AtenInteger("mask_type", type))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema, [scores, scores], new(dim, dense)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema,
            [scores, new(ScalarType.Bool, [1, 4])], new(dim, dense)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(schema,
            [scores, mask], new(new AtenInteger("dim", -3), dense)));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(AtenOperations.Resolve("_safe_softmax", "")!,
            [scores], new(dim, new AtenType("dtype", ScalarType.Int64))));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(
            new MaskedNormalization(OperationKind.MaskedSoftmaxGradient, 1), [scores, new(ScalarType.Float32, [4, 2]), mask]));
    }

    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
