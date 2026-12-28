using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using static InfiniteGPU.Compute.Operators.SparseAction;

namespace InfiniteGPU.RuntimeTests;

public sealed class SparseMatrixTests
{
    [Theory]
    [InlineData(SparseStorage.Csr)]
    [InlineData(SparseStorage.Csc)]
    public void StoredComponentsPreserveEmptySlicesAndBoundEveryByte(SparseStorage storage)
    {
        int rows = storage == SparseStorage.Csr ? 5 : 3;
        int columns = storage == SparseStorage.Csr ? 3 : 5;
        TensorSpec[] inputs = [new(ScalarType.Int64, [6]), new(ScalarType.Int64, [3]), new(ScalarType.Float32, [3])];
        byte[][] data = [Longs(0, 0, 2, 2, 3, 3), Longs(0, 2, 1), Floats(-1, 0, 7)];
        var source = new SparseMatrix(storage, Construct, rows, columns);
        foreach (var action in new[] { StoredIndices, StoredOffsets, StoredValues })
        {
            var projection = new SparseMatrix(storage, action, rows, columns);
            var expected = data[projection.FieldPort];
            int budget = data.Sum(d => d.Length) + 3 * SparseMatrix.CellBytes + expected.Length;
            RegionStep[] program = [new(source, [0, 1, 2]), new(projection, [3])];
            var region = new Region(inputs, program, [4], budget);
            var encoded = RegionModel.CompileCpu(region, default);
            var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(encoded), encoded, budget, default);
            var result = RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors[0];
            Assert.Equal(expected, result);
            Assert.Throws<InvalidDataException>(() => new Region(inputs, program, [4], budget - 1));
            if (action == StoredValues) continue;
            TensorSpec[] i32 = [new(ScalarType.Int32, [6]), new(ScalarType.Int32, [3]), inputs[2]];
            Assert.Throws<InvalidDataException>(() => new Region(i32, program, [4], budget));
        }
    }

    [Fact]
    public void ComponentsPreserveUnmergedStorageAndRejectPaddingOrBlockConfusion()
    {
        var pair = CoordinatePair(false);
        byte[][] inputs = [Longs(1, 0, 1, 2, 1, 2), Floats(3, -1, 4)];
        foreach (var action in new[] { StoredCoordinates, StoredValues })
        {
            var field = new SparseMatrix(SparseStorage.Coo, action, 2, 3);
            var region = new Region([pair.Values[0], pair.Values[1]], [pair.Steps[0], new(field, [2])], [3], 512);
            Assert.Equal(inputs[field.FieldPort], RegionRuntime.ManagedOnly.Execute(region, inputs, default, default).Tensors[0]);
            Assert.False(field.Consumes(new SparseMatrix(SparseStorage.Coo, EmptyCoo, 2, 3)));
            Assert.False(field.Consumes(new SparseMatrix(SparseStorage.Coo, FromDense, 2, 3)));
        }
        Assert.Throws<InvalidDataException>(() => new SparseMatrix(SparseStorage.Bsr, StoredOffsets, 4, 4));
        Assert.Throws<InvalidDataException>(() => new SparseMatrix(SparseStorage.Csr, StoredCoordinates, 4, 4));
        Assert.Throws<InvalidDataException>(() => new SparseMatrix(SparseStorage.Coo, StoredIndices, 4, 4));
    }

    [Fact]
    public void EmptyCooUsesOnePaddingCellAndRejectsChangedLiteral()
    {
        var empty = new SparseMatrix(SparseStorage.Coo, EmptyCoo, 2, 3);
        var project = new SparseMatrix(SparseStorage.Coo, Dense, 2, 3);
        var pair = new Region([new(ScalarType.Float32, [])],
            [new(empty, [0]), new(project, [1])], [2], 40);
        Assert.Equal(SparseMatrix.CellBytes, pair.Values[1].Bytes);
        var wire = RegionModel.CompileCpu(pair, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 40, default);
        Assert.Equal(new byte[24], RegionRuntime.ManagedOnly.Execute(restored, [Floats(0)], default, default).Tensors[0]);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(empty, [pair.Values[0]], [Floats(7)],
            pair.Values[1], new byte[SparseMatrix.CellBytes], default));
        Assert.Throws<InvalidDataException>(() => new Region([pair.Values[0]], pair.Steps, [2], 39));
    }

    [Fact]
    public void CoordinateDuplicatesAreSummedButNeverAcceptedAsCoalesced()
    {
        byte[][] data = [Longs(1, 0, 1, 2, 1, 2), Floats(3, -1, 4)];
        var program = CoordinatePair(false);
        var wire = RegionModel.CompileCpu(program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 4096, default);
        Assert.Equal(program.Steps[0].Operation, restored.Steps[0].Operation);
        Assert.Equal(program.Steps[1].Operation, restored.Steps[1].Operation);
        Assert.Equal(36, restored.Values[2].Bytes);
        var answer = RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors[0];
        Assert.Equal(Floats(0, -1, 0, 0, 0, 7), answer);
        var ordered = CoordinatePair(true);
        var specs = ordered.Values.Take(2).ToArray();
        void Encode(params long[] coords) => ManagedLinearAlgebra.Run(ordered.Steps[0].Operation, specs,
            [Longs(coords), data[1]], ordered.Values[2], new byte[36], default);
        Assert.Throws<InvalidDataException>(() => Encode(0, 1, 1, 1, 2, 2));
        Assert.Throws<InvalidDataException>(() => Encode(1, 0, 1, 0, 1, 2));
        Assert.Throws<InvalidDataException>(() => Encode(0, 1, 2, 0, 1, 2));
        Assert.Throws<InvalidDataException>(() => Encode(0, 1, 1, 0, 1, 3));
        Assert.Throws<InvalidDataException>(() => Encode(0, 1, 1, -1, 1, 2));
    }

    [Fact]
    public void ARecordIsNotAnExternalTensorAndCannotBeSplicedOrExported()
    {
        var region = CoordinatePair(true);
        TensorSpec[] inputs = [.. region.Values.Take(2)];
        Assert.Throws<InvalidDataException>(() => new Region(inputs, region.Steps, [2, 3], 4096));
        Assert.Throws<InvalidDataException>(() => new Region(inputs, [region.Steps[0]], [2], 4096));
        var mismatched = new SparseMatrix(SparseStorage.Coo, Dense, 3, 2, coalesced: true);
        Assert.Throws<InvalidDataException>(() => new Region(inputs, [region.Steps[0], new(mismatched, [2])], [3], 4096));
        Assert.Throws<InvalidDataException>(() => new Region([region.Values[2]],
            [new(region.Steps[1].Operation, [0])], [1], 4096));
        var stolen = new byte[36];
        Array.Fill(stolen, byte.MaxValue);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(region.Steps[1].Operation,
            [region.Values[2]], [stolen], region.Values[3], new byte[24], default));
    }

    [Fact]
    public void BlockStorageChecksBothExtentsAndSortedIndicesWithinEveryCompressedSlice()
    {
        var op = new SparseMatrix(SparseStorage.Bsc, Construct, 4, 6);
        TensorSpec[] inputs = [new(ScalarType.Int64, [3]), new(ScalarType.Int64, [2]),
            new(ScalarType.Float32, [2, 2, 3])];
        var cells = RegionShapes.Infer(op, inputs);
        Assert.Equal(144, cells.Bytes);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(
            new SparseMatrix(SparseStorage.Bsc, Construct, 3, 6), inputs));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(
            new SparseMatrix(SparseStorage.Bsc, Construct, 4, 5), inputs));
        var values = Floats(7, 8, 9, 10, 11, 12, 1, 2, 3, 4, 5, 6);
        var payload = new byte[cells.Bytes];
        void Pack(long[] slices, long[] indices) => ManagedLinearAlgebra.Run(op, inputs,
            [Longs(slices), Longs(indices), values], cells, payload, default);
        Assert.Throws<InvalidDataException>(() => Pack([0, 2, 2], [1, 0]));
        Assert.Throws<InvalidDataException>(() => Pack([0, 2, 2], [0, 0]));
        Assert.Throws<InvalidDataException>(() => Pack([0, 1, 2], [0, 2]));
        Assert.Throws<InvalidDataException>(() => Pack([0, 3, 2], [0, 1]));
        Assert.Throws<InvalidDataException>(() => Pack([0, 1, 1], [1, 0]));
        Pack([0, 1, 2], [1, 0]);
        var read = new SparseMatrix(SparseStorage.Bsc, Dense, 4, 6);
        var dense = RegionShapes.Infer(read, [cells]);
        var output = new byte[dense.Bytes];
        ManagedLinearAlgebra.Run(read, [cells], [payload], dense, output, default);
        Assert.Equal(Floats(0, 0, 0, 1, 2, 3, 0, 0, 0, 4, 5, 6,
            7, 8, 9, 0, 0, 0, 10, 11, 12, 0, 0, 0), output);
    }

    [Theory]
    [InlineData(Product, -3f, -2f)]
    [InlineData(RowMean, -1.5f, -2f)]
    [InlineData(RowMaximum, 1f, -2f)]
    [InlineData(RowMinimum, -4f, -2f)]
    public void SparseProductsRespectEmptyRowsAndNegativeValues(SparseAction action, float first, float last)
    {
        const int width = 39;
        var seed = new SparseMatrix(SparseStorage.Csr, Construct, 3, 2);
        var product = new SparseMatrix(SparseStorage.Csr, action, 3, 2);
        var region = new Region([new(ScalarType.Int64, [4]), new(ScalarType.Int64, [3]),
            new(ScalarType.Float32, [3]), new(ScalarType.Float32, [2, width])],
            [new(seed, [0, 1, 2]), new(product, [4, 3])], [5], 4096);
        Assert.True(region.IsPairedResult(1));
        var answer = RegionRuntime.ManagedOnly.Execute(region,
            [Longs(0, 2, 2, 3), Longs(0, 1, 0), Floats(1, -4, -2), Floats([.. Enumerable.Repeat(1f, 2 * width)])],
            default, default).Tensors[0];
        var expected = new[] { first, 0, last }.SelectMany(value => Enumerable.Repeat(value, width)).ToArray();
        Assert.Equal(Floats(expected), answer);
    }

    [Fact]
    public void InferredExtentsAreCheckedAgainAgainstTheActualInputs()
    {
        TensorSpec[] inputs = [new(ScalarType.Int64, [2, 2]), new(ScalarType.Float32, [2])];
        ReadOnlyMemory<byte>[] data = [Longs(1, 0, 3, 0), Floats(1, 2)];
        Assert.Equal((2, 4), SparseDimensions.Infer(SparseStorage.Coo, inputs, data, default));
        var op = new SparseMatrix(SparseStorage.Coo, Construct, 2, 4, inferSize: true);
        var cells = RegionShapes.Infer(op, inputs);
        void Encode(long col)
        {
            data[0] = Longs(1, 0, col, 0);
            ManagedLinearAlgebra.Run(op, inputs, data, cells, new byte[cells.Bytes], default);
        }
        Encode(3);
        Assert.Throws<InvalidDataException>(() => Encode(2));
        Assert.Throws<InvalidDataException>(() => Encode(4));
        Assert.Throws<InvalidDataException>(() => Encode(int.MaxValue));
        Assert.Throws<InvalidDataException>(() => Encode(-1));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => SparseDimensions.Infer(SparseStorage.Coo, inputs, data, cts.Token));
    }

    [Theory]
    [InlineData(SparseStorage.Coo, 2)]
    [InlineData(SparseStorage.Csr, 2)]
    [InlineData(SparseStorage.Csc, 2)]
    [InlineData(SparseStorage.Bsr, 12)]
    [InlineData(SparseStorage.Bsc, 12)]
    public void DenseConversionStoresOnlyLiveCellsOrEntireNonemptyBlocks(SparseStorage storage, int live)
    {
        bool block = storage is SparseStorage.Bsr or SparseStorage.Bsc;
        var op = new SparseMatrix(storage, FromDense, 4, 6, coalesced: storage == SparseStorage.Coo,
            blockRows: block ? 2 : 1, blockColumns: block ? 3 : 1);
        TensorSpec source = new(ScalarType.Float32, [4, 6]);
        var cells = RegionShapes.Infer(op, [source]);
        Assert.Equal(24 * SparseMatrix.CellBytes, cells.Bytes);
        var payload = new byte[cells.Bytes];
        var x = new float[24];
        x[5] = 4;
        x[13] = -3;
        var input = Floats(x);
        ManagedLinearAlgebra.Run(op, [source], [input], cells, payload, default);
        for (int i = 0; i < 24; ++i)
        {
            var row = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(i * SparseMatrix.CellBytes));
            Assert.Equal(i >= live, row == -1);
        }
        var dense = new SparseMatrix(storage, Dense, 4, 6, op.Coalesced);
        var output = new byte[input.Length];
        ManagedLinearAlgebra.Run(dense, [cells], [payload], source, output, default);
        Assert.Equal(input, output);
        input.AsSpan().Clear();
        ManagedLinearAlgebra.Run(op, [source], [input], cells, payload, default);
        ManagedLinearAlgebra.Run(dense, [cells], [payload], source, output, default);
        Assert.Equal(input, output);
        payload[0] = 0;
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(dense, [cells], [payload], source, output, default));
    }

    [Theory]
    [InlineData(Coalesce)]
    [InlineData(Softmax)]
    [InlineData(LogSoftmax)]
    public void AdjacentDuplicatesAreReducedBeforeSparseNormalization(SparseAction action)
    {
        var source = new SparseMatrix(SparseStorage.Coo, Construct, 3, 3);
        var stage = new SparseMatrix(SparseStorage.Coo, action, 3, 3, true);
        var dense = new SparseMatrix(SparseStorage.Coo, Dense, 3, 3, true);
        TensorSpec[] inputs = [new(ScalarType.Int64, [2, 4]), new(ScalarType.Float32, [4])];
        RegionStep[] steps = [new(source, [0, 1]), new(stage, [2]), new(dense, [3])];
        var program = new Region(inputs, steps, [4], 4096);
        Assert.Throws<InvalidDataException>(() => new Region(inputs, steps, [3, 4], 4096));
        Assert.Throws<InvalidDataException>(() => new Region(inputs, [steps[0], steps[1]], [3], 4096));
        var wire = RegionModel.CompileCpu(program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 4096, default);
        Assert.Equal(stage, restored.Steps[1].Operation);
        byte[][] data = [Longs(0, 0, 0, 2, 0, 2, 2, 1), Floats(2000, 1000, 1000, -1000)];
        var results = RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors[0];
        float common = action switch { Coalesce => 2000, Softmax => .5f, _ => -MathF.Log(2) };
        float single = action switch { Coalesce => -1000, Softmax => 1, _ => 0 };
        Assert.Equal(Floats(common, 0, common, 0, 0, 0, 0, single, 0), results);
        var records = new byte[48];
        ManagedLinearAlgebra.Run(source, inputs, [Longs(0, 0, 0, 2, 2, 0, 2, 1), data[1]], program.Values[2], records, default);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(stage, [program.Values[2]],
            [records], program.Values[3], new byte[48], default));
    }

    [Fact]
    public void DuplicateCoordinatesCannotBeRelabelledOrCountedTwiceForANorm()
    {
        TensorSpec[] input = [new(ScalarType.Int64, [2, 2]), new(ScalarType.Float32, [2])];
        var op = new SparseMatrix(SparseStorage.Coo, Construct, 1, 2);
        var spec = RegionShapes.Infer(op, input);
        var records = new byte[spec.Bytes];
        ManagedLinearAlgebra.Run(op, input, [Longs(0, 0, 0, 0), Floats(3, -4)], spec, records, default);
        var ordered = new SparseMatrix(SparseStorage.Coo, Reflag, 1, 2, true);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(ordered, [spec], [records],
            spec, new byte[records.Length], default));
        var norm = new SparseMatrix(SparseStorage.Coo, NormTwo, 1, 2, true);
        TensorSpec scalar = new(ScalarType.Float32, []);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(norm, [spec], [records],
            scalar, new byte[4], default));
        ManagedLinearAlgebra.Run(op, input, [Longs(0, 0, 0, 1), Floats(3, -4)], spec, records, default);
        var value = new byte[4];
        ManagedLinearAlgebra.Run(norm, [spec], [records], scalar, value, default);
        Assert.Equal(Floats(5), value);
    }

    [Fact]
    public void DuplicateDiagonalOffsetsAndIncompatibleBroadcastAxesAreRejected()
    {
        var diagonals = new SparseMatrix(SparseStorage.Coo, Diagonals, 3, 4);
        TensorSpec[] input = [new(ScalarType.Float32, [2, 4]), new(ScalarType.Int64, [2])];
        var rows = RegionShapes.Infer(diagonals, input);
        foreach (var offsets in new[] { Longs(-3, 0), Longs(1, 4), Longs(1, 1), Longs(2, 1) })
            Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(diagonals, input,
                [new byte[input[0].Bytes], offsets], rows, new byte[rows.Bytes], default));
        var repeat = new SparseMatrix(SparseStorage.Coo, ExpandRows, 5, 4);
        Assert.False(repeat.Consumes(diagonals));
        Assert.True(repeat.Consumes(new SparseMatrix(SparseStorage.Coo, Construct, 1, 4)));
        Assert.Equal(5 * rows.Bytes, RegionShapes.Infer(repeat, [rows]).Bytes);
    }

    [Theory]
    [InlineData(SumRows, 7)]
    [InlineData(ProductRows, 12)]
    public void CompressedRowReductionsSkipEmptyRowsAndKeepStructuralZeros(SparseAction reduction, float first)
    {
        var source = new SparseMatrix(SparseStorage.Csr, Construct, 3, 5);
        var stage = new SparseMatrix(SparseStorage.Csr, reduction, 3, 1, sourceColumns: 5);
        var dense = new SparseMatrix(SparseStorage.Csr, Dense, 3, 1);
        var program = new Region([new(ScalarType.Int64, [4]), new(ScalarType.Int64, [4]), new(ScalarType.Float32, [4])],
            [new(source, [0, 1, 2]), new(stage, [3]), new(dense, [4])], [5], 4096);
        var wire = RegionModel.CompileCpu(program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 4096, default);
        Assert.Equal(stage, restored.Steps[1].Operation);
        byte[][] data = [Longs(0, 2, 2, 4), Longs(1, 3, 2, 3), Floats(3, 4, 0, 7)];
        var result = RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors[0];
        Assert.Equal(Floats(first, 0, reduction == ProductRows ? 0 : 7), result);
        Assert.False(stage.Consumes(new SparseMatrix(SparseStorage.Csr, Construct, 3, 4)));
    }

    [Fact]
    public void SampledProductsValidateBothMatricesAndUseOnlyOriginalCoordinates()
    {
        var stage = new SparseMatrix(SparseStorage.Csr, SampledProduct, 2, 4, alpha: 2, beta: -.5f);
        TensorSpec records = new(ScalarType.UInt8, [2, 12]);
        TensorSpec left = new(ScalarType.Float32, [2, 2]);
        TensorSpec right = new(ScalarType.Float32, [2, 4]);
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(stage, [records, left, new(ScalarType.Float32, [3, 4])]));
        var program = new Region([new(ScalarType.Int64, [3]), new(ScalarType.Int64, [2]),
            new(ScalarType.Float32, [2]), left, right],
            [new(new SparseMatrix(SparseStorage.Csr, Construct, 2, 4), [0, 1, 2]), new(stage, [5, 3, 4]),
                new(new SparseMatrix(SparseStorage.Csr, Dense, 2, 4), [6])], [7], 4096);
        byte[][] data = [Longs(0, 1, 2), Longs(0, 3), Floats(2, 4), Floats(1, 2, 3, 4), Floats(1, 2, 3, 4, 5, 6, 7, 8)];
        var result = RegionRuntime.ManagedOnly.Execute(program, data, default, default).Tensors[0];
        Assert.Equal(Floats(21, 0, 0, 0, 0, 0, 0, 86), result);
    }

    [Fact]
    public void HybridProductsCannotExposePaddedRecordsOrChangeTheirSourceWidth()
    {
        var source = new SparseMatrix(SparseStorage.Coo, Construct, 2, 3, true);
        var hybrid = new SparseMatrix(SparseStorage.Coo, HybridProduct, 2, 2, sourceColumns: 3);
        Assert.True(hybrid.Consumes(source));
        Assert.False(new SparseMatrix(SparseStorage.Coo, HybridProduct, 2, 2, sourceColumns: 2).Consumes(source));
        Assert.False(new SparseMatrix(SparseStorage.Coo, Coalesce, 2, 2, true).Consumes(hybrid));
        var program = new Region([new(ScalarType.Int64, [2, 2]), new(ScalarType.Float32, [2]), new(ScalarType.Float32, [3, 2])],
            [new(source, [0, 1]), new(hybrid, [3, 2]), new(new SparseMatrix(SparseStorage.Coo, Dense, 2, 2), [4])], [5], 4096);
        Assert.Equal(4 * SparseMatrix.CellBytes, program.Values[4].Bytes);
        byte[][] data = [Longs(1, 1, 0, 2), Floats(3, 4), Floats(1, 2, 3, 4, 5, 6)];
        Assert.Equal(Floats(0, 0, 23, 30), RegionRuntime.ManagedOnly.Execute(program, data, default, default).Tensors[0]);
    }

    [Fact]
    public void AdjacentSourcesCannotBeReorderedReusedOrExposedAsByteTensors()
    {
        TensorSpec[] inputs = [new(ScalarType.Int64, [2, 2]), new(ScalarType.Float32, [2]),
            new(ScalarType.Int64, [2, 2]), new(ScalarType.Float32, [2])];
        var source = new SparseMatrix(SparseStorage.Coo, Construct, 2, 2, true);
        var product = new SparseMatrix(SparseStorage.Coo, SparseProduct, 2, 2, sourceColumns: 2);
        var dense = new SparseMatrix(SparseStorage.Coo, Dense, 2, 2);
        RegionStep a = new(source, [0, 1]), b = new(source, [2, 3]), end = new(dense, [6]);
        Region Build(int first, int second, params int[] results) =>
            new(inputs, [a, b, new(product, [first, second]), end], results, 4096);
        Assert.Throws<InvalidDataException>(() => Build(5, 4, 7));
        Assert.Throws<InvalidDataException>(() => Build(4, 4, 7));
        Assert.Throws<InvalidDataException>(() => Build(3, 5, 7));
        Assert.Throws<InvalidDataException>(() => Build(4, 5, 4, 7));
        Assert.Throws<InvalidDataException>(() => Build(4, 5, 6, 7));
        var program = Build(4, 5, 7);
        Assert.All(new[] { 1, 2, 3 }, i => Assert.True(program.IsPairedResult(i)));
        var wire = RegionModel.CompileCpu(program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(wire), wire, 4096, default);
        byte[][] data = [Longs(0, 1, 1, 0), Floats(-1, 4), Longs(0, 1, 0, 1), Floats(3, 5)];
        Assert.Equal(Floats(0, -5, 12, 0), RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors[0]);
    }

    [Fact]
    public void SparseSoftmaxGradientsRequireMatchingCoordinates()
    {
        var op = new SparseMatrix(SparseStorage.Coo, Construct, 1, 3, true);
        var next = new SparseMatrix(SparseStorage.Coo, SoftmaxGradient, 1, 3);
        TensorSpec[] inputs = [new(ScalarType.Int64, [2, 2]), new(ScalarType.Float32, [2])];
        var records = RegionShapes.Infer(op, inputs);
        byte[] Pack(byte[] indices, params float[] values)
        {
            var cells = new byte[records.Bytes];
            ManagedLinearAlgebra.Run(op, inputs, [indices, Floats(values)], records, cells, default);
            return cells;
        }
        var output = Pack(Longs(0, 0, 0, 2), .5f, .5f);
        var mismatch = Pack(Longs(0, 0, 0, 1), 0, 0);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(next, [records, records, records],
            [output, output, mismatch], records, new byte[records.Bytes], default));
    }

    [Fact]
    public void SparseEmbeddingBagReusesTheValidatedMeanPartition()
    {
        TensorSpec[] inputs = [new(ScalarType.Float32, [2, 2]), new(ScalarType.Int64, [3]),
            new(ScalarType.Int64, [2]), new(ScalarType.Int64, [3]), new(ScalarType.Int64, [2])];
        var source = new SparseMatrix(SparseStorage.Coo, BagGrad, 4, 2);
        var program = new Region(inputs, [new(source, [0, 1, 2, 3, 4]),
            new(new SparseMatrix(SparseStorage.Coo, Dense, 4, 2), [5])], [6], 4096);
        byte[][] data = [Floats(4, 6, 4, 8), Longs(1, 2, 1), Longs(0, 2), Longs(0, 0, 1), Longs(2, 1)];
        var restored = RegionRuntime.ManagedOnly.Execute(program, data, default, default).Tensors[0];
        Assert.Equal(Floats(0, 0, 6, 11, 2, 3, 0, 0), restored);
        void Check(byte[] indices, byte[] counts) => ManagedLinearAlgebra.Run(source, inputs,
            [data[0], indices, data[2], data[3], counts], program.Values[5], new byte[72], default);
        Assert.Throws<InvalidDataException>(() => Check(data[1], Longs(1, 2)));
        Assert.Throws<InvalidDataException>(() => Check(Longs(4, 2, 1), data[4]));
        Assert.Throws<InvalidDataException>(() => Check(Longs(-1, 2, 1), data[4]));
    }

    [Fact]
    public void CsrSolveReusesLuWorkspaceAndFailsClosedOnSingularSystems()
    {
        TensorSpec[] inputs = [new(ScalarType.Int64, [4]), new(ScalarType.Int64, [7]),
            new(ScalarType.Float32, [7]), new(ScalarType.Float32, [3])];
        var source = new SparseMatrix(SparseStorage.Csr, Construct, 3, 3);
        var solve = new SparseMatrix(SparseStorage.Csr, SolveSystem, 3, 3);
        RegionStep[] stages = [new(source, [0, 1, 2]), new(solve, [4, 3])];
        const int budget = 32 + 56 + 28 + 12 + 7 * SparseMatrix.CellBytes + 12 + (5 * 9 + 3) * 8 + 3 * 4;
        var program = new Region(inputs, stages, [5], budget);
        Assert.Equal(budget, program.TensorBytes);
        Assert.True(RegionWork.Estimate(program) >= 8 * 27);
        Assert.Throws<InvalidDataException>(() => new Region(inputs, stages, [5], budget - 1));
        Assert.Throws<InvalidDataException>(() => new SparseMatrix(SparseStorage.Coo, SolveSystem, 3, 3));
        Assert.Throws<InvalidDataException>(() => new SparseMatrix(SparseStorage.Csr, SolveSystem, 3, 4));
        Assert.Throws<InvalidDataException>(() => RegionShapes.Infer(solve, [program.Values[4], new(ScalarType.Float32, [3, 1])]));
        var encoded = RegionModel.CompileCpu(program, default);
        var restored = RegionModel.ReadCpu(ModelProto.Parser.ParseFrom(encoded), encoded, budget, default);
        byte[][] data = [Longs(0, 2, 4, 7), Longs(1, 2, 0, 1, 0, 1, 2), Floats(2, 1, 1, -1, 2, 1, 1), Floats(3, 1, 7)];
        var result = RegionRuntime.ManagedOnly.Execute(restored, data, default, default).Tensors[0];
        var x = MemoryMarshal.Cast<byte, float>(result.AsSpan());
        Assert.InRange(MathF.Abs(2 * x[1] + x[2] - 3), 0, 1e-6f);
        Assert.InRange(MathF.Abs(x[0] - x[1] - 1), 0, 1e-6f);
        Assert.InRange(MathF.Abs(2 * x[0] + x[1] + x[2] - 7), 0, 1e-6f);
        var cells = new byte[7 * SparseMatrix.CellBytes];
        ManagedLinearAlgebra.Run(source, inputs[..3], [data[0], data[1], Floats(2, 1, 1, -1, 2, -2, 0)],
            program.Values[4], cells, default);
        Assert.Throws<InvalidDataException>(() => ManagedLinearAlgebra.Run(solve, [program.Values[4], inputs[3]],
            [cells, data[3]], inputs[3], new byte[12], default));
    }

    private static Region CoordinatePair(bool ordered) =>
        new([new(ScalarType.Int64, [2, 3]), new(ScalarType.Float32, [3])],
            [new(new SparseMatrix(SparseStorage.Coo, Construct, 2, 3, ordered), [0, 1]),
                new(new SparseMatrix(SparseStorage.Coo, Dense, 2, 3, ordered), [2])], [3], 4096);

    private static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    private static byte[] Longs(params long[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}
