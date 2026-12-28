using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using Onnx;
using Xunit;
using ProgramRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SparseReductionTests
{
    private static ProgramRegion Region(long budget = 1 << 20, ScalarType indices = ScalarType.Int64) =>
        new([new(indices, [4]), new(indices, [3]), new(ScalarType.Float32, [3]),
            new(ScalarType.Float32, [3, 2]), new(ScalarType.Float32, [3, 2]), new(ScalarType.Int64, [3, 2])],
            [new(new SparseMatrix(SparseStorage.Csr, SparseAction.Construct, 3, 3), [0, 1, 2]),
             new(new SparseMatrix(SparseStorage.Csr, SparseAction.MaximumAdjoint, 3, 3), [6, 3, 4, 5])],
            [7], budget);

    private static byte[][] Inputs(long first = 0, long empty = 3, float right = -2)
    {
        static byte[] I(params long[] data) => MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
        static byte[] F(params float[] data) => MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
        return [I(0, 2, 2, 3), I(0, 2, 1), F(2, -1, 3), F(1, 2, 5, 4, 3, -1),
            F(4, 1, -3, 5, right, -5), I(first, 1, empty, 3, 2, 2)];
    }

    [Fact]
    public void CheckedDenseProjectionSurvivesTransportAndChargesEveryPort()
    {
        var program = Region();
        var wire = RegionModel.CompileCpu(program, default);
        var decoded = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 1 << 20, default);
        var result = RegionRuntime.ManagedOnly.Execute(decoded, Inputs(), default, default).Tensors[0];
        Assert.Equal(new float[] { 2, 0, 9, -3, 0, -2 }, MemoryMarshal.Cast<byte, float>(result).ToArray());
        Assert.Equal(program.TensorBytes, decoded.TensorBytes);
        Assert.Throws<InvalidDataException>(() => Region(program.TensorBytes - 1));
        Assert.Throws<InvalidDataException>(() => Region(indices: ScalarType.Int32));
    }

    [Fact]
    public void RejectsWrongExtremaForeignRowsMissingSentinelsTiesAndChangedData()
    {
        var program = Region();
        void Reject(byte[][] values) => Assert.Throws<InvalidDataException>(() =>
            RegionRuntime.ManagedOnly.Execute(program, values, default, default));
        Reject(Inputs(first: -1));
        Reject(Inputs(first: 1));
        Reject(Inputs(first: 2));
        Reject(Inputs(first: 3));
        Reject(Inputs(first: long.MaxValue));
        Reject(Inputs(empty: 0));
        Reject(Inputs(right: -8));
        Reject(Inputs(right: -9));
        Reject(Inputs(right: float.NaN));
    }
}

