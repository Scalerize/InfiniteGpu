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

public sealed class AverageGradientTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(2, false, false)]
    [InlineData(3, false, false)]
    [InlineData(2, true, false)]
    [InlineData(3, true, false)]
    [InlineData(2, false, true)]
    [InlineData(3, false, true)]
    public void NormalizesEachWindowIndependentlyAndPreservesChannels(int rank, bool padded, bool global)
    {
        int size = 1 << rank;
        long[] source = [1, 2, .. Enumerable.Repeat(2L, rank - 1), 4];
        long[] target = [1, 2, .. Enumerable.Repeat(padded ? 2L : 1L, rank - 1), global ? 1 : padded ? 3 : 2];
        long[] kernel = [.. Enumerable.Repeat(2L, rank)];
        long[] pad = [.. Enumerable.Repeat(padded ? 1L : 0L, rank)];
        var op = new AveragePoolAdjoint(rank, global ? null : new(OperationKind.AveragePool, kernel, kernel, pad, []));
        var gradient = new TensorSpec(ScalarType.Float32, target);
        var data = new TensorSpec(ScalarType.Float32, source);
        Region Build(long budget) => new([gradient, data], [new(op, [0, 1])], [2], budget);
        int channels = 2, perChannel = gradient.Bytes / (sizeof(float) * channels);
        long constants = (size + (padded ? perChannel : 1)) * sizeof(float);
        long workspace = global ? gradient.Bytes + sizeof(float) + source.Length * sizeof(long)
            : constants + 2 * gradient.Bytes + data.Bytes + source.Length * 2 * sizeof(long);
        long budget = gradient.Bytes + data.Bytes * 2 + workspace;
        var region = Build(budget);
        Assert.Equal(budget, region.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Build(budget - 1));
        Assert.Equal(channels * (2 * size + (global ? 1 : perChannel * (2 * size + 1))), RegionWork.Estimate(region));
        var graph = RegionModel.Compile(region, default);
        PortableRoundTrip.Check(region, graph);
        Assert.Throws<InvalidDataException>(() => PortableRegionGraph.Read(graph, default));
        float[] values = [.. Enumerable.Repeat(1f, perChannel), .. Enumerable.Repeat(-2f, perChannel)];
        byte[][] inputs = [Bytes(values), new byte[data.Bytes]];
        float[] expected = new float[data.Bytes / sizeof(float)];
        for (int i = 0; i < expected.Length; ++i)
        {
            float slope = i < 2 * size ? 1f : -2f;
            expected[i] = slope / (global ? 2 * size : padded ? (i % 4 is 0 or 3 ? 1 : 2) : size);
        }
        using var session = OrtRegionBackend.Cpu(1).Compile(region, default);
        Assert.Equal(Bytes(expected), Assert.Single(session.Run(inputs, default)));
        StrictGpuOracle.VerifyIfRequested(log, region, inputs, [Bytes(expected)]);
    }

    [Fact]
    public void OverlapAccumulatesButSkippedTailCellsStayZero()
    {
        Check(1, [4, 8, 12, 16], [1, 3, 2, 4, 10, 6, 3, 7, 4]);
        Check(2, [4], [1, 1, 0, 1, 1, 0, 0, 0, 0]);

        static void Check(int stride, float[] slope, float[] expected)
        {
            var op = new AveragePoolAdjoint(2, new(OperationKind.AveragePool, [2, 2], [stride, stride], [], []));
            var shape = new TensorSpec(ScalarType.Float32, [1, 1, 3, 3]);
            int width = stride == 1 ? 2 : 1;
            var region = new Region([new(ScalarType.Float32, [1, 1, width, width]), shape],
                [new(op, [0, 1])], [2], 4096);
            using var session = OrtRegionBackend.Cpu(1).Compile(region, default);
            var actual = Assert.Single(session.Run([Bytes(slope), new byte[shape.Bytes]], default));
            Assert.Equal(Bytes(expected), actual);
        }
    }

    [Fact]
    public void RefuseMismatchedGradientsUnverifiedModesAndExcessiveFilterSizes()
    {
        var input = new TensorSpec(ScalarType.Float32, [1, 1, 4, 4]);
        var slope = new TensorSpec(ScalarType.Float32, [1, 1, 2, 2]);
        Assert.Throws<NotSupportedException>(() => RegionShapes.Infer(new AveragePoolAdjoint(2), [slope, input]));
        var op = new AveragePoolAdjoint(2, new(OperationKind.AveragePool, [2, 2], [2, 2], [], []));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(op, [input, slope]));
        var large = new AveragePoolAdjoint(2, new(OperationKind.AveragePool, [1024, 1024], [], [], []));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(large,
            [new(ScalarType.Float32, [1, 1, 1, 1]), new(ScalarType.Float32, [1, 1, 1024, 1024])]));
        var schema = AtenOperations.Resolve("avg_pool2d_backward", "")!;
        foreach (bool ceil in new[] { false, true })
            Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(schema, [slope, input],
                new(new AtenIntegers("kernel_size", [2, 2]), new AtenIntegers("stride", [2, 2]),
                    new AtenIntegers("padding", [0, 0]), new AtenFlag("ceil_mode", ceil),
                    new AtenFlag("count_include_pad", false), ceil ? new AtenNone("divisor_override") :
                        new AtenInteger("divisor_override", 1))));
    }

    private static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
