using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using Onnx;
using Xunit;
using static InfiniteGPU.Compute.Operators.SparseIndexFunction;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.RuntimeTests;

public sealed class SparseIndexTests
{
    [Fact]
    public void RepackedRowsPreserveEmptyIntervalsAndRejectUnorderedCoordinates()
    {
        var op = new SparseIndexTransform(CompressRows, 5);
        var input = new TensorSpec(ScalarType.Int32, [4]);
        var output = RegionShapes.Infer(op, [input]);
        var result = new byte[output.Bytes];
        void Run(params int[] values) => ManagedLinearAlgebra.Run(op, [input], [Ints(values)], output, result, default);
        Run(1, 1, 3, 3);
        Assert.Equal(new long[] { 0, 0, 2, 2, 4, 4 }, MemoryMarshal.Cast<byte, long>(result).ToArray());
        Assert.Throws<InvalidDataException>(() => Run(-1, 0, 2, 3));
        Assert.Throws<InvalidDataException>(() => Run(0, 3, 2, 3));
        Assert.Throws<InvalidDataException>(() => Run(0, 1, 2, 5));
        Assert.Throws<InvalidDataException>(() => new SparseIndexTransform(CompressRows, 5, transpose: true));
    }

    [Fact]
    public void ColumnAndOffsetBoundsAreCheckedBeforeAccessAndNarrowing()
    {
        var op = new SparseIndexTransform(ExpandRows, int32: true);
        TensorSpec[] inputs = [new(ScalarType.Int64, [4]), new(ScalarType.Int64, [3])];
        var output = RegionShapes.Infer(op, inputs);
        var result = new byte[output.Bytes];
        void Run(long[] rows, long column) => ManagedLinearAlgebra.Run(op, inputs,
            [Longs(rows), Longs(5, 1, column)], output, result, default);
        Run([0, 1, 1, 3], 7);
        Assert.Equal(Ints(0, 2, 2, 5, 1, 7), result);
        Assert.Throws<InvalidDataException>(() => Run([0, 1, 1, 3], -1));
        Assert.Throws<InvalidDataException>(() => Run([0, 1, 1, 3], (long)int.MaxValue + 1));
        Assert.Throws<InvalidDataException>(() => Run([1, 1, 2, 3], 1));
        Assert.Throws<InvalidDataException>(() => Run([0, 3, 1, 3], 1));
        Assert.Throws<InvalidDataException>(() => Run([0, 1, 2, 4], 1));
    }

    [Fact]
    public void StridesAndOffsetsRoundTripOnlyForBoundedShapes()
    {
        var op = new SparseIndexTransform(Strides);
        var offsets = new SparseIndexTransform(Offsets);
        TensorSpec input = new(ScalarType.Int64, [2, 3]);
        var region = new Region([input], [new(op, [0]), new(offsets, [0])], [1, 2], 1024);
        var wire = RegionModel.CompileCpu(region, default);
        var program = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 1024, default);
        var actual = RegionRuntime.ManagedOnly.Execute(program, [Longs(2, 3, 4, 1, 3, 8)], default, default).Tensors;
        Assert.Equal(Longs(12, 4, 1, 24, 8, 1), actual[0]);
        Assert.Equal(Longs(0, 24), actual[1]);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(op, [input],
            [Longs(1, 2, 3, 4, long.MaxValue, 8)], input, new byte[input.Bytes], default));
    }

    [Fact]
    public void PaddingAndFlatteningRequireOneConsistentBoundedOffsetVector()
    {
        var op = new SparseIndexTransform(Pad, 3, padding: -2);
        TensorSpec[] specs = [new(ScalarType.Float32, [3]), new(ScalarType.Int32, [4])];
        var dense = RegionShapes.Infer(op, specs);
        var output = new byte[dense.Bytes];
        var data = Floats(1, 2, 3);
        var indices = Ints(0, 1, 1, 3);
        ManagedLinearAlgebra.Run(op, specs, [data, indices], dense, output, default);
        Assert.Equal(Floats(1, -2, -2, -2, -2, -2, 2, 3, -2), output);
        var back = new SparseIndexTransform(RemovePadding, 3);
        var restored = new byte[data.Length];
        ManagedLinearAlgebra.Run(back, [dense, specs[1]], [output, indices], specs[0], restored, default);
        Assert.Equal(data, restored);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(back, [dense, specs[1]],
            [output, Ints(0, 2, 1, 3)], specs[0], restored, default));
        Assert.Throws<InvalidDataException>(() => new SparseIndexTransform(Pad, 3, padding: float.NaN));
        var step = new FxStep(FxOp.Aten, 0, Call: new("_padded_dense_to_jagged_forward", "", [0, 1], new()));
        var graph = new FxRegion(0, 2, [step], [2]);
        FxTensor[] tensors = [new(FxElementType.Float32, [3, 3], output), new(FxElementType.Int32, [4], indices)];
        Assert.Throws<NotSupportedException>(() => FxBinding.ForExecution(graph, tensors, 1024, false, default));
    }

    private static byte[] Ints(params int[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Longs(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
