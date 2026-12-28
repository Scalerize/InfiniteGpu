using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class PackedRowsTests
{
    private static byte[] Index(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Rows(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 3)]
    [InlineData(true, 65)]
    [InlineData(false, 65)]
    public void MixedProgramPreservesBatchAndTimeOrder(bool batchFirst, int width)
    {
        var data = new PackedSequence(PackedAction.Data, 3, 5, 4, 3, batchFirst);
        var sizes = new PackedSequence(PackedAction.BatchSizes, 3, 5, 4, 3, batchFirst);
        var padded = new PackedSequence(PackedAction.Padded, 3, 5, 4, 3, padding: -3);
        var lengths = new PackedSequence(PackedAction.Lengths, 3, 5, 4, 3);
        var program = new Region([new(ScalarType.Float32, batchFirst ? [3, 4, width] : [4, 3, width]),
            new(ScalarType.Int64, [3])],
            [new(data, [0, 1]), new(sizes, [0, 1]), new(padded, [2, 3]), new(lengths, [2, 3]),
                new(new MatrixResultCopy(), [4])], [2, 3, 5, 6], 1 << 20);
        var wire = PortableRegionGraph.Compile(program);
        var restored = PortableRegionGraph.Read(wire);
        Assert.Equal(data, restored.Steps[0].Operation);
        Assert.Equal(padded, restored.Steps[2].Operation);
        float[] input = [.. Enumerable.Range(1, 12 * width).Select(x => (float)x)];
        var actual = RegionRuntime.ManagedOnly.Execute(restored, [Rows(input), Index(3, 1, 1)], default, default).Tensors;
        int[] positions = batchFirst ? [0, 4, 8, 1, 2] : [0, 1, 2, 3, 6];
        float[] packed = [.. positions.SelectMany(i => input.Skip(i * width).Take(width))];
        Assert.Equal(Rows(packed), actual[0]);
        Assert.Equal(Index(3, 1, 1), actual[1]);
        Assert.Equal(Index(3, 1, 1), actual[2]);
        var expected = Enumerable.Repeat(-3f, input.Length).ToArray();
        int[] destinations = [0, 1, 2, 3, 6];
        for (int i = 0; i < destinations.Length; i++)
            Array.Copy(packed, i * width, expected, destinations[i] * width, width);
        Assert.Equal(Rows(expected), actual[3]);
    }

    [Fact]
    public void MetadataMustReproduceTheExternalLengthsExactly()
    {
        FxBinding Bind(params long[] lengths) => FxBinding.ForExecution(new(0, 2,
            [new(FxOp.Aten, 0, Call: new("_pack_padded_sequence", "", [0, 1],
                new(new AtenFlag("batch_first", false))) { Output = 1 })], [2]),
            [new(FxElementType.Float32, [4, 3, 1], new byte[48]),
                new(FxElementType.Int64, [3], Index(lengths))], 4096, false, default);
        var binding = Bind(4, 2, 1);
        binding.ValidateOutputs([new(FxElementType.Int64, [4], Index(3, 2, 1, 1))]);
        Assert.Throws<InvalidDataException>(() =>
            binding.ValidateOutputs([new(FxElementType.Int64, [4], Index(3, 2, 2, 0))]));
        Assert.Throws<InvalidDataException>(() => Bind(3, 1, 2));
        Assert.Throws<InvalidDataException>(() => Bind(4, 3, 0));
        Assert.Throws<InvalidDataException>(() => Bind(5, 1, 1));
        Assert.Throws<InvalidDataException>(() => Bind(long.MaxValue, 1, 1));
    }

    [Fact]
    public void ClaimsCannotResizeOrReorderPackedStorage()
    {
        var packed = new PackedSequence(PackedAction.Data, 2, 4, 3, 3);
        var inputs = new TensorSpec[] { new(ScalarType.Float32, [3, 2, 1]), new(ScalarType.Int64, [2]) };
        var shape = RegionShapes.Infer(packed, inputs);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(packed, inputs,
            [new byte[24], Index(3, 2)], shape, new byte[16], default));
        Assert.Throws<OperationCanceledException>(() => ManagedLinearAlgebra.Run(packed, inputs,
            [new byte[24], Index(3, 1)], shape, new byte[16], new CancellationToken(true)));
        var indices = new PackedSequence(PackedAction.RowMap, 4, 2, 1, 1);
        PackedRows.CheckMetadata(indices, [0, 1, 0, 1], [-1, 0, -1, 1]);
        Assert.Throws<InvalidDataException>(() => PackedRows.CheckMetadata(indices, [0, 1, 0, 1], [-1, 1, -1, 0]));
        Assert.Throws<InvalidDataException>(() => PackedRows.CheckMetadata(indices, [0, 1, 2, 1], [-1, 0, -1, 1]));
    }
}
