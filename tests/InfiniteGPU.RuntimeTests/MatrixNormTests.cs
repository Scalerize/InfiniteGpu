using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class MatrixNormTests(ITestOutputHelper log)
{
    [Fact]
    public void ColumnAndSliceNormsBoundIntermediatesBeforeExecution()
    {
        Verify(new ColumnNorm(0, -1, false, false), Fp(2, 3), 89,
            Bytes(1, -2, 3, 4, 5, 0), Bytes(7));
        Verify(new ColumnNorm(-2, 1, true, true), Fp(2, 3), 89,
            Bytes(1, -2, 3, 4, 5, 0), Bytes(3));
        Verify(new SliceRenorm(-1, 5), Fp(2, 2), 86, Bytes(0, 6, 1, 8), Bytes(0, 3, 1, 4));
        Verify(new PowerBasis(3, false), Fp(3), 104, Bytes(-3, 0, 2), Bytes(9, -3, 1, 0, 0, 1, 4, 2, 1));
    }

    [Fact]
    public void RejectsUnsupportedOrdersDuplicateAxesAndOutOfProfileWidths()
    {
        var matrix = AtenOperations.Resolve("linalg_matrix_norm", "")!;
        PortableOperation Bind(long order, long[] dims) => AtenOperations.Bind(matrix, [Fp(2, 3, 4)],
            new(new AtenInteger("ord", order), new AtenIntegers("dim", dims)));
        Assert.Throws<NotSupportedException>(() => Bind(2, [0, 1]));
        Assert.Throws<InvalidDataException>(() => Bind(1, [1, -2]));
        Assert.Throws<InvalidDataException>(() => Bind(1, [-4, 0]));
        Assert.Throws<InvalidDataException>(() => Bind(-1, [0]));
        var op = Assert.IsType<ColumnNorm>(Bind(-1, [2, 0]));
        var layout = new MatrixNormLayout(op, Fp(2, 3, 4));
        Assert.True(Fp(3).Matches(layout.Output));
        Assert.Equal(0, layout.ColumnAxis);
        Assert.Throws<InvalidDataException>(() => new SliceRenorm(0, float.PositiveInfinity));
        Assert.Throws<InvalidDataException>(() => new SliceRenorm(0, -1));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new SliceRenorm(-1, 1), [Fp(4)]));
        Assert.Throws<InvalidDataException>(() => new PowerBasis(65, true));
        Assert.Throws<InvalidDataException>(() => new PowerBasis(1, false));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(new PowerBasis(2, true), [Fp()]));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(AtenOperations.Resolve("linalg_norm", "ord_str")!,
            [Fp(2, 2)], new(new AtenText("ord", "nuc"))));
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(AtenOperations.Resolve("vander", "")!,
            [Fp(2, 2)], new()));
    }

    private void Verify(PortableOperation op, TensorSpec spec, long bytes, byte[] input, byte[] expected)
    {
        Region Build(long budget) => new([spec], [new(op, [0])], [1], budget);
        var region = Build(bytes);
        Assert.Equal(bytes, region.TensorBytes);
        Assert.True(RegionWork.Estimate(region) > 0);
        Assert.Throws<InvalidDataException>(() => Build(bytes - 1));
        var engine = new RegionRuntime([OrtRegionBackend.Cpu(1)]);
        Assert.Equal(expected, engine.Execute(region, [input], default, default).Tensors.Single());
        StrictGpuOracle.VerifyIfRequested(log, region, [input], [expected]);
    }

    private static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    private static byte[] Bytes(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
