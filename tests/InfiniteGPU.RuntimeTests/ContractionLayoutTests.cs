using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class ContractionLayoutTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(OperationKind.CrossProduct, 228)]
    [InlineData(OperationKind.KroneckerProduct, 272)]
    [InlineData(OperationKind.BilinearProduct, 328)]
    [InlineData(OperationKind.MultiDot, 80)]
    public void LayoutChargesEveryViewAndIntermediate(OperationKind kind, int limit)
    {
        var op = new DenseContraction(kind);
        var square = Fp(2, 2);
        TensorSpec[] inputs = kind switch
        {
            OperationKind.CrossProduct => [Fp(2, 3), Fp(1, 3)],
            OperationKind.KroneckerProduct => [square, square],
            OperationKind.BilinearProduct => [square, square, Fp(2, 2, 2), Fp(2)],
            _ => [square, square, square]
        };
        Region Build(long budget) => new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])],
            [inputs.Length], budget);
        var region = Build(limit);
        Assert.Equal(limit, region.TensorBytes);
        var estimate = RegionWork.Estimate(region, out var workload);
        Assert.True(estimate > 0 && workload.Fits(estimate));
        Assert.Equal(kind switch
        {
            OperationKind.MultiDot => 32,
            OperationKind.BilinearProduct => 48,
            _ => 0
        }, workload.MatMul);
        Assert.Throws<InvalidDataException>(() => Build(limit - 1));
        var a = Bytes(1, 2, 3, 4);
        var b = Bytes(2, 1, -1, 3);
        byte[][] data = kind switch
        {
            OperationKind.CrossProduct => [Bytes(1, 2, 3, -1, 0, 1), Bytes(4, 5, 6)],
            OperationKind.KroneckerProduct => [a, b],
            OperationKind.BilinearProduct => [a, b, Bytes(1, 0, 0, 1, 0, 1, 1, 0), Bytes(1, -2)],
            _ => [a, b, Bytes(2, 0, 1, -1)]
        };
        var expected = kind switch
        {
            OperationKind.CrossProduct => Bytes(-3, 6, -3, -5, 10, -5),
            OperationKind.KroneckerProduct => Bytes(2, 1, 4, 2, -1, 3, -2, 6, 6, 3, 8, 4, -3, 9, -4, 12),
            OperationKind.BilinearProduct => Bytes(5, 3, 10, 3),
            _ => Bytes(7, -7, 19, -15)
        };
        var engine = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        Assert.Equal(expected, engine.Execute(region, data, default, default).Tensors.Single());
        StrictGpuOracle.VerifyIfRequested(log, region, data, [expected]);
    }

    [Fact]
    public void FusedProductDistinguishesReluFromTheNonlinearGeluRange()
    {
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        byte[][] data = [Bytes(1, 2, 3, 4), Bytes(2, 1, -1, 3), Bytes(-1, -6, -4, -13)];
        float[] Apply(bool gelu)
        {
            var op = new ActivatedProduct(gelu);
            var program = new Region([Fp(2, 2), Fp(2, 2), Fp(2, 2)], [new(op, [0, 1, 2])], [3], 80);
            return MemoryMarshal.Cast<byte, float>(Assert.Single(runtime.Execute(program, data, default, default).Tensors)).ToArray();
        }
        Assert.Equal(new float[] { 0, 1, 0, 2 }, Apply(false));
        float[] expected = [-.15865525f, .84134475f, -.045500264f, 1.9544997f];
        var actual = Apply(true);
        for (int i = 0; i < expected.Length; ++i)
            Assert.InRange(Math.Abs(actual[i] - expected[i]), 0, 1e-6f);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FusedProductKeepsTheMatrixBudgetAndActivation(bool gelu)
    {
        var op = new ActivatedProduct(gelu, 2, -1);
        Region Build(long budget) => new([Fp(2, 2), Fp(2, 2), Fp(2)], [new(op, [0, 1, 2])], [3], budget);
        var program = Build(72);
        Assert.Equal(72, program.TensorBytes);
        var estimate = RegionWork.Estimate(program, out var workload);
        Assert.True(workload.Fits(estimate));
        Assert.Equal(20, workload.Gemm);
        Assert.Throws<InvalidDataException>(() => Build(71));
        byte[][] data = [Bytes(2, 0, 0, 2), Bytes(4, 5, 6, 7), Bytes(2, 5)];
        var expected = Bytes(14, 15, 22, 23);
        var runtime = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        Assert.Equal(expected, runtime.Execute(program, data, default, default).Tensors.Single());
        StrictGpuOracle.VerifyIfRequested(log, program, data, [expected]);
        Assert.Throws<InvalidDataException>(() => new ActivatedProduct(gelu, 0, 1));
        Assert.Throws<InvalidDataException>(() => new ActivatedProduct(gelu, 1, 0));
    }

    [Fact]
    public void MatrixChainIsOrderedByArithmeticCostAndCannotMaterializeAnOversizedIntermediate()
    {
        var op = new DenseContraction(OperationKind.MultiDot);
        var layout = new ContractionLayout(op, [Fp(100, 2), Fp(2, 300), Fp(300, 3)]);
        Assert.Equal(new ContractionLayout.Pair(1, 2), layout.Chain[0]);
        Assert.Equal(new ContractionLayout.Pair(0, 3), layout.Chain[1]);
        Assert.Equal(24, layout.Workspace);
        Assert.Equal(2 * (2 * 300 * 3 + 100 * 2 * 3), layout.Work);
        Assert.True(Fp(100, 3).Matches(layout.Output));
        Assert.Throws<InvalidDataException>(() => new ContractionLayout(op, [Fp(1, 2), Fp(3, 4)]));
        Assert.Throws<InvalidDataException>(() => new ContractionLayout(op, [Fp(2, 1), Fp(1), Fp(1, 2)]));
        Assert.Throws<InvalidDataException>(() => new ContractionLayout(op, [Fp(50000, 1), Fp(1, 50000)]));
        Assert.Throws<InvalidDataException>(() => new ContractionLayout(op, Enumerable.Repeat(Fp(1, 1), 65).ToArray()));
    }

    [Fact]
    public void AxisContractionsRejectMismatchedCountsRepeatedAxesAndSingletonExpansion()
    {
        var schema = AtenOperations.Resolve("tensordot", "")!;
        PortableOperation Bind(long[] axes, long[] other) => AtenOperations.Bind(schema, [Fp(2, 3), Fp(3, 1)],
            new(new AtenIntegers("dims_self", axes), new AtenIntegers("dims_other", other)));
        var sum = Assert.IsType<EinsteinSum>(Bind([-1], [0]));
        Assert.Equal("ab,bc->ac", sum.Equation.Expression);
        Assert.Throws<InvalidDataException>(() => Bind([1], []));
        Assert.Throws<InvalidDataException>(() => Bind([1, -1], [0, 1]));
        Assert.Throws<InvalidDataException>(() => Bind([1], [-3]));
        Assert.Throws<NotSupportedException>(() => Bind([0], [1]));
        Assert.Throws<InvalidDataException>(() => new ContractionLayout(
            new(OperationKind.CrossProduct), [Fp(2, 2), Fp(2, 2)]));
        Assert.Throws<InvalidDataException>(() => new ContractionLayout(
            new(OperationKind.BilinearProduct), [Fp(2, 3), Fp(3, 3), Fp(1, 3, 3)]));
    }

    private static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
