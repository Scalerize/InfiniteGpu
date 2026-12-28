using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class MetricTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(OperationKind.DistanceMatrix, 176)]
    [InlineData(OperationKind.DistanceMatrixGradient, 354)]
    [InlineData(OperationKind.CondensedDistance, 164)]
    [InlineData(OperationKind.CondensedDistanceGradient, 355)]
    public void EveryPairUsesTheOriginalSourcesAndTheRecordedDistances(OperationKind kind, int limit)
    {
        var op = new VectorMetric(kind);
        var left = Fp(3, 2);
        var right = Fp(2, 2);
        var pairs = op.Condensed ? Fp(3) : Fp(3, 2);
        TensorSpec[] primal = op.Condensed ? [left] : [left, right];
        TensorSpec[] inputs = op.Reverse ? [pairs, .. primal, pairs] : primal;
        var operands = Enumerable.Range(0, inputs.Length).ToArray();
        TensorRegion Build(int bytes) => new(inputs, [new(op, [.. operands])], [inputs.Length], bytes);
        var region = Build(limit);
        Assert.Equal(limit, region.TensorBytes);
        Assert.True(RegionWork.Estimate(region) > 0);
        Assert.Throws<InvalidDataException>(() => Build(limit - 1));
        var x = Bytes(0, 0, 3, 0, 0, 4);
        var y = Bytes(0, 0, 3, 4);
        byte[][] data = kind switch
        {
            OperationKind.DistanceMatrix => [x, y],
            OperationKind.CondensedDistance => [x],
            OperationKind.CondensedDistanceGradient => [Bytes(1, 2, 5), x, Bytes(3, 4, 5)],
            _ => [Bytes(-2, 5, 1, 2, 4, -1), x, y, Bytes(0, 10, 6, 8, 8, 6)]
        };
        var expected = kind switch
        {
            OperationKind.DistanceMatrix => Bytes(0, 5, 3, 4, 4, 3),
            OperationKind.CondensedDistance => Bytes(3, 4, 5),
            OperationKind.CondensedDistanceGradient => Bytes(-1, -2, 4, -4, -3, 6),
            _ => Bytes(-1.5f, -2, .5f, -1, .5f, 2)
        };
        var actual = new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(region, data, default, default).Tensors;
        Assert.Equal(expected, Assert.Single(actual));
        StrictGpuOracle.VerifyIfRequested(log, region, data, [expected]);
    }

    [Fact]
    public void AugmentedDistanceMatrixPreservesCancellationAndBoundsEveryOperand()
    {
        TensorRegion Build(int bytes) => new([Fp(3, 2), Fp(2, 2)],
            [new(new VectorMetric(OperationKind.DistanceMatrix, useProduct: true), [0, 1])], [2], bytes);
        var matrix = Build(384);
        Assert.Equal(384, matrix.TensorBytes);
        long work = RegionWork.Estimate(matrix, out var workload);
        Assert.True(workload.Fits(work));
        Assert.Equal(48, workload.MatMul);
        Assert.Throws<InvalidDataException>(() => Build(383));
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        byte[][] data = [Bytes(0, 0, 3, 0, 0, 4), Bytes(0, 0, 3, 4)];
        var expected = Bytes(0, 5, 3, 4, 4, 3);
        Assert.Equal(expected, runtime.Execute(matrix, data, default, default).Tensors.Single());
        StrictGpuOracle.VerifyIfRequested(log, matrix, data, [expected]);
        byte[][] near = [Bytes(4194304, 1), Bytes(4194304, 2)];
        foreach (bool product in new[] { true, false })
        {
            var op = new VectorMetric(OperationKind.DistanceMatrix, useProduct: product);
            var r = new TensorRegion([Fp(1, 2), Fp(1, 2)], [new(op, [0, 1])], [2], 1024);
            Assert.Equal(Bytes(product ? 0 : 1), runtime.Execute(r, near, default, default).Tensors.Single());
        }
    }

    [Fact]
    public void UnsupportedReductionsModesBatchesAndTemporariesFailDuringBinding()
    {
        var direct = AtenOperations.Resolve("cdist", "")!;
        var forced = new AtenArguments(new AtenInteger("compute_mode", 2));
        Assert.True(Fp(3, 4, 7).Matches(AtenOperations.BindCall(direct, [Fp(3, 4, 5), Fp(3, 7, 5)], new()).Result));
        Assert.True(Fp(26, 3).Matches(AtenOperations.BindCall(direct, [Fp(26, 2), Fp(3, 2)], forced).Result));
        Assert.True(Assert.IsType<VectorMetric>(AtenOperations.Bind(direct, [Fp(26, 2), Fp(3, 2)], new())).UseProduct);
        Assert.False(Assert.IsType<VectorMetric>(AtenOperations.Bind(direct, [Fp(25, 2), Fp(3, 2)], new())).UseProduct);
        Assert.False(Assert.IsType<VectorMetric>(AtenOperations.Bind(direct, [Fp(26, 2), Fp(3, 2)], forced)).UseProduct);
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(direct, [Fp(2, 2), Fp(3, 2)],
            new(new AtenInteger("compute_mode", 3))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(direct, [Fp(2, 2), Fp(3, 2)], new(new AtenNumber("p", 1))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(direct, [Fp(1, 3, 2), Fp(4, 3, 2)], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(direct, [Fp(10000, 100), Fp(10000, 100)], forced));
        var packed = AtenOperations.Resolve("pdist", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(packed, [Fp(1, 2)], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(packed, [Fp(363, 2)], new()));
        var reverse = AtenOperations.Resolve("_pdist_backward", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(reverse, [Fp(2), Fp(3, 2), Fp(3)],
            new(new AtenNumber("p", 2))));
        var similarity = AtenOperations.Resolve("cosine_similarity", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(similarity, [Fp(2, 2), Fp(2, 2)],
            new(new AtenNumber("eps", 0))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(similarity, [Fp(2, 2), Fp(2, 2)],
            new(new AtenInteger("dim", -3))));
    }

    private static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
