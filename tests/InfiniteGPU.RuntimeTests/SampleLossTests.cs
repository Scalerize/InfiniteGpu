using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SampleLossTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(OperationKind.BinaryLogitsLoss, 132)]
    [InlineData(OperationKind.SoftMarginLoss, 220)]
    [InlineData(OperationKind.SoftMarginGradient, 180)]
    [InlineData(OperationKind.HingeEmbeddingLoss, 152)]
    [InlineData(OperationKind.MarginRankingLoss, 152)]
    [InlineData(OperationKind.KullbackLeiblerLoss, 136)]
    [InlineData(OperationKind.PoissonLoss, 260)]
    [InlineData(OperationKind.CosineEmbeddingLoss, 240)]
    [InlineData(OperationKind.TripletMarginLoss, 228)]
    public void ReductionAndIntermediateSizesAreAccountedFor(OperationKind kind, int expected)
    {
        var op = kind switch
        {
            OperationKind.TripletMarginLoss => new SampleLoss(kind, LossReduction.None, 1, swap: true),
            OperationKind.PoissonLoss => new SampleLoss(kind, LossReduction.None, logInput: true, full: true),
            _ => new SampleLoss(kind, LossReduction.None)
        };
        var matrix = Fp(2, 2);
        TensorSpec[] inputs = !op.Accepts(3) ? [matrix, matrix] :
            [matrix, matrix, kind == OperationKind.CosineEmbeddingLoss ? Fp(2) : matrix];
        TensorRegion Build(int bytes) => new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])],
            [inputs.Length], bytes);
        var region = Build(expected);
        Assert.Equal(expected, region.TensorBytes);
        Assert.True(RegionWork.Estimate(region) > 0);
        Assert.Throws<InvalidDataException>(() => Build(expected - 1));
        Assert.True((op.Embeddings ? Fp(2) : matrix).Matches(region.Values[^1]));
    }

    [Fact]
    public void StirlingCorrectionMasksZeroAndOneBeforeReduction()
    {
        var objective = new SampleLoss(OperationKind.PoissonLoss, LossReduction.None, logInput: true, full: true);
        var program = new TensorRegion([Fp(4), Fp(4)], [new(objective, [0, 1])], [2], 4096);
        var output = Run(program, [Bytes(0, 0, 0, 0), Bytes(0, 1, 2, 5)]);
        foreach (var (i, n) in new[] { (0, 0), (1, 1), (2, 2), (3, 5) })
        {
            double correction = n <= 1 ? 0 : n * Math.Log(n) - n + .5 * Math.Log(Math.Tau * n);
            Assert.InRange(Math.Abs(output[i] - (1 + correction)), 0, 2e-6);
        }
    }

    [Fact]
    public void TripletsReduceOnlyTheLastAxisAndSwapTheTwoNegativeDistances()
    {
        var loss = new SampleLoss(OperationKind.TripletMarginLoss, LossReduction.None, 1, swap: true);
        var program = new TensorRegion([Fp(2, 2), Fp(2, 2), Fp(2, 2)], [new(loss, [0, 1, 2])], [3], 228);
        byte[][] inputs = [Bytes(0, 0, 1, 1), Bytes(3, 4, 1, 3), Bytes(6, 8, 1, 2)];
        Assert.Equal(new float[] { 1, 2 }, Run(program, inputs));
        StrictGpuOracle.VerifyIfRequested(log, program, inputs, [Bytes(1, 2)]);
    }

    [Fact]
    public void BinaryLogitsKeepTheTailAndAvoidOverflow()
    {
        var loss = new SampleLoss(OperationKind.BinaryLogitsLoss, LossReduction.None);
        var program = new TensorRegion([Fp(4), Fp(4)], [new(loss, [0, 1])], [2], 132);
        var result = Run(program, [Bytes(-120, 120, -.75f, 20), Bytes(1, 0, .5f, 1)]);
        Assert.Equal(120f, result[0]);
        Assert.Equal(120f, result[1]);
        Assert.InRange(Math.Abs(result[2] - (Math.Log(1 + Math.Exp(-.75)) + .375)), 0, 1e-6);
        Assert.InRange(result[3], 2.060e-9f, 2.062e-9f);
    }

    [Fact]
    public void UnknownReductionsWeightsBroadcastingAndInvalidTripletsFailDuringBinding()
    {
        var binary = AtenOperations.Resolve("binary_cross_entropy_with_logits", "")!;
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(binary, [Fp(2, 2), Fp(2)], new()));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(binary, [Fp(2), Fp(2), Fp(2)], new()));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(binary, [Fp(2), Fp(2)], new(new AtenInteger("reduction", 3))));
        var triple = AtenOperations.Resolve("triplet_margin_loss", "")!;
        TensorSpec[] inputs = [Fp(3), Fp(3), Fp(3)];
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(triple, inputs, new(new AtenNumber("p", 1))));
        Assert.Throws<InvalidDataException>(() => AtenOperations.Bind(triple, inputs, new(new AtenNumber("margin", 0))));
        Assert.Throws<InvalidDataException>(() => new SampleLoss(OperationKind.SoftMarginLoss, LossReduction.None, swap: true));
        Assert.Throws<InvalidDataException>(() => new SampleLoss(OperationKind.PoissonLoss, LossReduction.Sum, epsilon: float.NaN));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(
            new SampleLoss(OperationKind.CosineEmbeddingLoss, LossReduction.Mean), [Fp(2, 1), Fp(2, 1), Fp(2, 1)]));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(
            new SampleLoss(OperationKind.SoftMarginGradient, LossReduction.Mean), inputs));
    }

    private static float[] Run(TensorRegion program, byte[][] data) =>
        MemoryMarshal.Cast<byte, float>(new RegionRuntime([OrtRegionBackend.Cpu(1)]).Execute(program, data,
            default, default).Tensors.Single().AsSpan()).ToArray();

    private static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
