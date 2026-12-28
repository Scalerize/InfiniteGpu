using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SparseTileTests
{
    private static readonly TensorSpec Matrix = new(ScalarType.Float16, [64,64]);
    private static readonly TensorSpec Mask = new(ScalarType.UInt8, [8,8,8]);

    private static byte[] Source()
    {
        ushort[] values = new ushort[64 * 64];
        for (int i = 0; i < values.Length; ++i)
            values[i] = BitConverter.HalfToUInt16Bits((Half)(1 + (i / 64 % 4) * 4 + i % 4));
        return MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    }

    private static byte[] Run(MatrixRoutine op, byte[] input, byte[]? mask = null)
    {
        TensorSpec[] shapes = mask == null ? [Matrix] : [Matrix, Mask];
        var output = new MatrixLayout(op, shapes).Output;
        var result = new byte[output.Bytes];
        ManagedLinearAlgebra.Run(op, shapes, mask == null ? [input] : [input,mask], output, result, default);
        return result;
    }

    [Fact]
    public void AdjacentSelectionsShareOneMaskAndIndependentProjectionsRetainTheirOrdering()
    {
        RegionStep[] steps = [.. Enumerable.Range(0, 5).Select(i =>
            new RegionStep(new MatrixRoutine(MatrixFunction.SparseTile, i), [0]))];
        long budget = Matrix.Bytes * 2L + 2 * Mask.Bytes + Mask.Bytes + 16 * sizeof(uint);
        var region = new Region([Matrix], steps, [1,2,3,4,5], budget);
        Assert.Throws<InvalidDataException>(() => new Region([Matrix], steps, [1,2,3,4,5], budget - 1));
        var wire = RegionModel.CompileCpu(region, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, budget, default);
        Assert.Equal(ScalarType.Int16, restored.Values[2].Type);
        Assert.True(restored.Values[2].PhysicalPort().Dimensions.AsSpan().SequenceEqual([64L,2,2,2]));
        var input = Source();
        var outputs = RegionRuntime.ManagedOnly.Execute(restored, [input], default, default).Tensors;
        for (int i = 0; i < 5; ++i)
            Assert.Equal(Run(new(MatrixFunction.SparseTile, i), input), outputs[i]);
        var mask = outputs[4];
        for (int i = 0; i < mask.Length; i += 2)
        {
            Assert.Equal(0x33, mask[i]);
            Assert.Equal(0xcc, mask[i + 1]);
        }
        Assert.Equal(outputs[0], Run(new(MatrixFunction.ApplyTile), input, mask));
        Assert.Equal(outputs[2], Run(new(MatrixFunction.ApplyTile, 1), input, mask));
    }

    [Fact]
    public void SignedZerosArePreservedForPrunedValuesAndAbsoluteSelection()
    {
        var input = Source();
        byte[] mask = Run(new(MatrixFunction.SparseTile, 4), input);
        for (int i = 1; i < input.Length; i += 2) input[i] |= 0x80;
        Assert.Equal(mask, Run(new(MatrixFunction.SparseAbsTile, 4), input));
        var dense = Run(new(MatrixFunction.ApplyTileDense), input, mask);
        Assert.Equal(BitConverter.HalfToUInt16Bits((Half)(-1)), BitConverter.ToUInt16(dense, 0));
        Assert.Equal(0x8000, BitConverter.ToUInt16(dense, 4));
        mask[0] = 0x55;
        Assert.Throws<InvalidDataException>(() => Run(new(MatrixFunction.ApplyTileDense), input, mask));
        Assert.Throws<InvalidDataException>(() => Run(new(MatrixFunction.ApplyTile), input, mask));
    }

    [Fact]
    public void TiesInvalidDimensionsAndForgedMetadataAreRejected()
    {
        var select = new MatrixRoutine(MatrixFunction.SparseTile, 4);
        Assert.Throws<InvalidDataException>(() => Run(select, new byte[Matrix.Bytes]));
        var input = Source();
        input[1] = 0x7c;
        Assert.Throws<InvalidDataException>(() => Run(select, input));
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(select, [new(ScalarType.Float16, [64, 32])]));
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(select, [new(ScalarType.Float32, [64, 64])]));
        Assert.Throws<InvalidDataException>(() => new MatrixLayout(new(MatrixFunction.ApplyTile),
            [Matrix, new(ScalarType.UInt8, [8, 8, 7])]));
        var metadata = new TensorSpec(ScalarType.Int16, [64,2,2]);
        Assert.Throws<InvalidDataException>(() => new Region([metadata],
            [new(new TensorOperation(OperationKind.Identity), [0])], [1], 4096));
    }
}
