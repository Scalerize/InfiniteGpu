using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.SparseAction;

namespace InfiniteGPU.Runtime;

internal static partial class SparseMatrixKernel
{
    internal static TensorSpec Shape(SparseMatrix op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs.Any(x => x.IsAffineQuantized)) throw Invalid();
        if (op.IsIndexedGradient) return GradientShape(op, inputs);
        if (op.Action == EmptyCoo)
        {
            if (inputs[0].Type != ScalarType.Float32 || !inputs[0].Dimensions.IsEmpty) throw Invalid();
            return new(ScalarType.UInt8, [1, SparseMatrix.CellBytes]);
        }
        if (op.Action == Diagonals)
        {
            if (inputs[0].Type != ScalarType.Float32 || inputs[0].Dimensions is not [var lines, _] ||
                inputs[1].Type != ScalarType.Int64 || inputs[1].Dimensions is not [var offsets] || offsets != lines)
                throw Invalid();
            return new(ScalarType.UInt8, [inputs[0].Bytes / sizeof(float), SparseMatrix.CellBytes]);
        }
        if (op.Action == FromDense)
        {
            if (inputs[0].Type != ScalarType.Float32 || inputs[0].Dimensions is not [var m, var size] ||
                m != op.Rows || size != op.Columns) throw Invalid();
            return new(ScalarType.UInt8, [inputs[0].Bytes / sizeof(float), SparseMatrix.CellBytes]);
        }
        if (op.Action == Construct)
        {
            var indices = inputs[0];
            var values = inputs[^1];
            if (values.Type != ScalarType.Float32 || values.Dimensions.IsEmpty) throw Invalid();
            long count = values.Dimensions[0];
            if (op.Storage == SparseStorage.Coo)
            {
                if (values.Dimensions.Length != 1 || indices.Type != ScalarType.Int64 ||
                    indices.Dimensions is not [2, var entries] || entries != count) throw Invalid();
            }
            else
            {
                if (indices.Type is not (ScalarType.Int32 or ScalarType.Int64) || inputs[1].Type != indices.Type ||
                    inputs[1].Dimensions is not [var entries] || entries != count) throw Invalid();
                bool block = op.Storage is SparseStorage.Bsr or SparseStorage.Bsc;
                if (values.Dimensions.Length != (block ? 3 : 1)) throw Invalid();
                long height = block ? values.Dimensions[1] : 1;
                long width = block ? values.Dimensions[2] : 1;
                if (op.Rows % height != 0 || op.Columns % width != 0) throw Invalid();
                long rows = op.Rows / height, columns = op.Columns / width;
                long major = op.Storage is SparseStorage.Csr or SparseStorage.Bsr ? rows : columns;
                if (indices.Dimensions is not [var length] || length != major + 1 || count > rows * columns)
                    throw Invalid();
            }
            return new(ScalarType.UInt8, [values.Bytes / sizeof(float), SparseMatrix.CellBytes]);
        }

        var cells = inputs[op.MatrixSlot];
        if (cells.Type != ScalarType.UInt8 || cells.Dimensions is not [_, SparseMatrix.CellBytes]) throw Invalid();
        if (op.IsExtremeAdjoint)
        {
            if (inputs[1].Type != ScalarType.Float32 || inputs[1].Dimensions is not [var outputRows, var features] ||
                outputRows != op.Rows || inputs[2].Type != ScalarType.Float32 ||
                !inputs[2].Dimensions.AsSpan().SequenceEqual([op.Columns, features]) ||
                inputs[3].Type != ScalarType.Int64 ||
                !inputs[3].Dimensions.AsSpan().SequenceEqual([outputRows, features])) throw Invalid();
            return inputs[2];
        }
        if (op.IsField) return op.Action switch
        {
            StoredCoordinates => new(ScalarType.Int64, [2, cells.Dimensions[0]]),
            StoredOffsets => new(ScalarType.Int64, [1L + (op.Storage == SparseStorage.Csr ? op.Rows : op.Columns)]),
            StoredIndices => new(ScalarType.Int64, [cells.Dimensions[0]]),
            StoredValues => new(ScalarType.Float32, [cells.Dimensions[0]]),
            _ => throw Invalid()
        };
        if (op.RecordInputs > 1)
        {
            for (int i = 1; i < op.RecordInputs; ++i)
                if (inputs[i].Type != ScalarType.UInt8 || inputs[i].Dimensions is not [_, SparseMatrix.CellBytes])
                    throw Invalid();
            if (op.Action == SparseAddProduct &&
                (inputs[2].Type != ScalarType.Float32 || inputs[2].Dimensions is not [var shared, var features] ||
                    shared != op.SourceColumns || features != op.Columns)) throw Invalid();
            if (op.Action is SparseProduct or SparseAddProduct)
                return new(ScalarType.UInt8, [checked((long)op.Rows * op.Columns), SparseMatrix.CellBytes]);
            return op.Action == Copy ? inputs[1] : cells;
        }
        if (op.Action == SolveSystem) return SolveLayout(op, inputs[1]).Output;
        if (op.Action == Dense) return new(ScalarType.Float32, [op.Rows, op.Columns]);
        if (op.Action is Sum or NormOne or NormTwo) return new(ScalarType.Float32, []);
        if (op.Action == HybridProduct)
        {
            if (inputs[1].Type != ScalarType.Float32 || inputs[1].Dimensions is not [var rows, var columns] ||
                rows != op.SourceColumns || columns != op.Columns) throw Invalid();
            return new(ScalarType.UInt8, [checked((long)op.Rows * op.Columns), SparseMatrix.CellBytes]);
        }
        if (op.Action == SampledProduct)
        {
            if (inputs[1].Type != ScalarType.Float32 || inputs[2].Type != ScalarType.Float32 ||
                inputs[1].Dimensions is not [var height, var inner] || inputs[2].Dimensions is not [var shared, var width] ||
                height != op.Rows || width != op.Columns || inner != shared) throw Invalid();
        }
        if (op.Action == Mask && (inputs[0].Type != ScalarType.Float32 ||
            inputs[0].Dimensions is not [var maskRows, var maskWidth] ||
            maskRows != op.Rows || maskWidth != op.Columns)) throw Invalid();
        if (op.Action == SumBackward && (inputs[0].Type != ScalarType.Float32 ||
            !inputs[0].Dimensions.IsEmpty)) throw Invalid();
        if (op.IsBroadcast)
        {
            long copies = checked((op.Action == ExpandRows ? 1L : op.Columns) *
                (op.Action == ExpandColumns ? 1L : op.Rows));
            return new(ScalarType.UInt8, [checked(copies * cells.Dimensions[0]), SparseMatrix.CellBytes]);
        }
        if (op.ProducesRecords) return cells;
        var right = inputs[^1];
        if (right.Type != ScalarType.Float32 || right.Dimensions is not [var k, var n] || k != op.Columns)
            throw Invalid();
        TensorSpec output = new(ScalarType.Float32, [op.Rows, n]);
        if (op.Action == AddProduct && !inputs[0].Matches(output)) throw Invalid();
        return output;
    }

    internal static MatrixLayout SolveLayout(SparseMatrix op, TensorSpec rhs)
    {
        if (op.Action != SolveSystem || rhs.Type != ScalarType.Float32 ||
            rhs.Dimensions is not [var rows] || rows != op.Rows) throw Invalid();
        return new(new MatrixRoutine(MatrixFunction.Solve), [new(ScalarType.Float32, [rows, rows]), rhs]);
    }

    // Load the checked CSR values into the existing LU workspace directly. No
    // second dense matrix allocation, including when a row contains no entries.
    internal static void LoadSystem(ReadOnlySpan<byte> cells, int size, Span<double> coefficients,
        CancellationToken token)
    {
        int used = OrderedLength(cells, size, size, token);
        for (int i = 0; i < used; i += Stride)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            coefficients[checked(Row(cells, i) * size + Column(cells, i))] = Value(cells, i);
        }
    }

    internal static void Run(SparseMatrix op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data, TensorSpec output,
        Span<byte> result, CancellationToken token)
    {
        if (!Shape(op, inputs).Matches(output)) throw Invalid();
        if (op.Action == SolveSystem)
        {
            ManagedLinearAlgebra.SolveSystem(SolveLayout(op, inputs[1]), data, result, token);
            return;
        }
        if (op.Action == EmptyCoo)
        {
            // Empty COO values use exactly one padding record. An actual zero
            // entry at (0,0) would have a different count and coalescing status.
            if (BinaryPrimitives.ReadInt32LittleEndian(data[0].Span) != 0) throw Invalid();
            FillTail(result, 0, token);
            return;
        }
        if (op.IsIndexedGradient)
        {
            EncodeGradient(op, inputs, data, result, token);
            return;
        }
        if (op.Action == FromDense)
        {
            ConvertDense(op, MemoryMarshal.Cast<byte, float>(data[0].Span), result, token);
            return;
        }
        if (op.Action == Construct)
        {
            if (op.InferSize && SparseDimensions.Infer(op.Storage, inputs, data, token) != (op.Rows, op.Columns))
                throw Invalid();
            Encode(op, inputs, data, result, token);
            return;
        }
        if (op.Action == Diagonals)
        {
            PlaceDiagonals(op, inputs[0], MemoryMarshal.Cast<byte, float>(data[0].Span),
                MemoryMarshal.Cast<byte, long>(data[1].Span), result, token);
            return;
        }
        var cells = data[op.MatrixSlot].Span;
        if (op.IsExtremeAdjoint)
        {
            ExtremeAdjoint(op, checked((int)output.Dimensions[1]), data, result, token);
            return;
        }
        if (op.IsField)
        {
            ProjectField(op, cells, result, token);
            return;
        }
        if (op.RecordInputs > 1)
        {
            Combine(op, data, result, token);
            return;
        }
        if (op.Action is Mask or SumBackward or SampledProduct or SumRows or ProductRows)
        {
            ProjectValues(op, inputs, data, result, token);
            return;
        }
        if (op.Action == ResizeClear)
        {
            FillTail(result, 0, token);
            return;
        }
        if (op.ProducesRecords && op.Action != HybridProduct)
        {
            Transform(op, cells, result, token);
            return;
        }
        var target = MemoryMarshal.Cast<byte, float>(result);
        int width = op.Action == HybridProduct ? op.Columns :
            op.Action is Dense or Sum or NormOne or NormTwo ? 1 : (int)output.Dimensions[1];
        int inputWidth = op.Action == HybridProduct ? op.SourceColumns : op.Columns;
        if (op.Action == HybridProduct) target = target[..checked(op.Rows * width)];
        var right = MemoryMarshal.Cast<byte, float>(data[^1].Span);
        var bias = MemoryMarshal.Cast<byte, float>(data[0].Span);
        if (op.Action == AddProduct && op.Beta != 0)
        {
            for (int i = 0; i < target.Length; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                target[i] = bias[i] * op.Beta;
            }
        }
        else target.Clear();

        int lastRow = -1, lastColumn = -1, count = 0;
        bool padding = false;
        for (int i = 0; i < cells.Length; i += SparseMatrix.CellBytes)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int row = BinaryPrimitives.ReadInt32LittleEndian(cells[i..]);
            int column = BinaryPrimitives.ReadInt32LittleEndian(cells[(i + 4)..]);
            float value = BinaryPrimitives.ReadSingleLittleEndian(cells[(i + 8)..]);
            if (row == -1 && column == -1 && BitConverter.SingleToInt32Bits(value) == 0)
            {
                padding = true;
                continue;
            }
            if (padding || (uint)row >= op.Rows || (uint)column >= inputWidth || !float.IsFinite(value)) throw Invalid();
            if (op.Action == Dense)
            {
                target[row * op.Columns + column] += value;
                continue;
            }
            if (op.Action == Sum)
            {
                target[0] += value;
                continue;
            }

            // Do not reorder or silently combine duplicates before a product.
            if (row < lastRow || row == lastRow && column <= lastColumn) throw Invalid();
            if (op.Action is NormOne or NormTwo)
            {
                target[0] += op.Action == NormOne ? MathF.Abs(value) : value * value;
                lastRow = row;
                lastColumn = column;
                continue;
            }
            if (row != lastRow)
            {
                if (op.Action == RowMean && count > 1)
                    Divide(target.Slice(lastRow * width, width), count, token);
                count = 0;
            }
            lastRow = row;
            lastColumn = column;
            var dst = target.Slice(row * width, width);
            var src = right.Slice(column * width, width);
            float weight = op.Alpha * value;
            int k = 0;
            if (Vector.IsHardwareAccelerated && op.Action is Product or AddProduct or RowMean or HybridProduct)
                for (; k <= width - Vector<float>.Count; k += Vector<float>.Count)
                {
                    if ((k & 4095) == 0) token.ThrowIfCancellationRequested();
                    (new Vector<float>(src[k..]) * weight + new Vector<float>(dst[k..])).CopyTo(dst[k..]);
                }
            for (; k < width; ++k)
            {
                if ((k & 4095) == 0) token.ThrowIfCancellationRequested();
                float item = weight * src[k];
                dst[k] = op.Action switch
                {
                    RowMaximum => count == 0 ? item : MathF.Max(dst[k], item),
                    RowMinimum => count == 0 ? item : MathF.Min(dst[k], item),
                    _ => dst[k] + item
                };
            }
            ++count;
        }
        if (op.Action == NormTwo) target[0] = MathF.Sqrt(target[0]);
        // The output's first third doubles as the dense product accumulator.
        // Expand in reverse so a record never overwrites an unread scalar.
        if (op.Action == HybridProduct)
            for (int i = target.Length - 1; i >= 0; --i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                Write(result, i, i / width, i % width, target[i]);
            }
        if (op.Action == RowMean && count > 1) Divide(target.Slice(lastRow * width, width), count, token);
    }

    private static void Divide(Span<float> row, int count, CancellationToken token)
    {
        for (int i = 0; i < row.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            row[i] /= count;
        }
    }

    internal static void ValidateIndices(SparseMatrix op, TensorSpec[] inputs,
        ReadOnlyMemory<byte>[] data, CancellationToken token)
    {
        if (op.Action != Construct || data.Length != inputs.Length - 1) throw Invalid();
        _ = Shape(op, inputs);
        for (int i = 0; i < data.Length; ++i)
            if (data[i].Length != inputs[i].Bytes) throw Invalid();
        Encode(op, inputs, data, default, token, validateOnly: true);
    }

    private static void Encode(SparseMatrix op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        Span<byte> result, CancellationToken token, bool validateOnly = false)
    {
        var values = validateOnly ? default : MemoryMarshal.Cast<byte, float>(data[^1].Span);
        if (op.Storage == SparseStorage.Coo)
        {
            var indices = MemoryMarshal.Cast<byte, long>(data[0].Span);
            int count = checked((int)inputs[^1].Dimensions[0]);
            for (int i = 0; i < count; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                long row = indices[i], column = indices[count + i];
                if ((ulong)row >= (ulong)op.Rows || (ulong)column >= (ulong)op.Columns ||
                    op.Coalesced && i > 0 && (row < indices[i - 1] ||
                        row == indices[i - 1] && column <= indices[count + i - 1])) throw Invalid();
                if (!validateOnly) Write(result, i, (int)row, (int)column, values[i]);
            }
            return;
        }
        bool rows = op.Storage is SparseStorage.Csr or SparseStorage.Bsr;
        int height = inputs[^1].Dimensions.Length == 1 ? 1 : (int)inputs[^1].Dimensions[1];
        int width = inputs[^1].Dimensions.Length == 1 ? 1 : (int)inputs[^1].Dimensions[2];
        var outer = new SparseIndexKernel.IndexReader(inputs[0], data[0].Span);
        var inner = new SparseIndexKernel.IndexReader(inputs[1], data[1].Span);
        if (outer[0] != 0 || outer[outer.Count - 1] != inner.Count) throw Invalid();
        int limit = rows ? op.Columns / width : op.Rows / height;
        int pos = 0, index = 0;
        for (int major = 0; major + 1 < outer.Count; ++major)
        {
            if ((major & 4095) == 0) token.ThrowIfCancellationRequested();
            long end = outer[major + 1];
            if (end < pos || end > inner.Count) throw Invalid();
            long prior = -1;
            for (; pos < end; ++pos)
            {
                if ((pos & 4095) == 0) token.ThrowIfCancellationRequested();
                long minor = inner[pos];
                if (minor <= prior || minor >= limit) throw Invalid();
                prior = minor;
                if (validateOnly) continue;
                int row = (rows ? major : (int)minor) * height;
                int column = (rows ? (int)minor : major) * width;
                for (int i = 0; i < height; ++i)
                    for (int j = 0; j < width; ++j)
                    {
                        if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
                        Write(result, index, row + i, column + j, values[index]);
                        ++index;
                    }
            }
        }
        if (index != values.Length) throw Invalid();
    }

    private static void Write(Span<byte> result, int i, int row, int column, float value)
    {
        if (!float.IsFinite(value)) throw Invalid();
        var cell = result[(i * SparseMatrix.CellBytes)..];
        BinaryPrimitives.WriteInt32LittleEndian(cell, row);
        BinaryPrimitives.WriteInt32LittleEndian(cell[4..], column);
        BinaryPrimitives.WriteSingleLittleEndian(cell[8..], value);
    }

    private static InvalidDataException Invalid() => new("Invalid sparse matrix layout, coordinate or value.");
}
