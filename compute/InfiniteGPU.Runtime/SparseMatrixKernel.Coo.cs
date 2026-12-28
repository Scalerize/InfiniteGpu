using System.Buffers.Binary;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.SparseAction;

namespace InfiniteGPU.Runtime;

internal static partial class SparseMatrixKernel
{
    // Require sorted, distinct offsets, avoiding an auxiliary index or a
    // quadratic duplicate scan. The source index within a line is its column.
    private static void PlaceDiagonals(SparseMatrix op, TensorSpec spec, ReadOnlySpan<float> values,
        ReadOnlySpan<long> offsets, Span<byte> result, CancellationToken token)
    {
        int width = (int)spec.Dimensions[1], index = 0;
        for (int i = 0; i < offsets.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            long offset = offsets[i];
            if (offset <= -op.Rows || offset >= op.Columns || i > 0 && offset <= offsets[i - 1]) throw Invalid();
            int first = Math.Max((int)offset, 0);
            long last = Math.Min(Math.Min(width, op.Columns), op.Rows + offset);
            for (int column = first; column < last; ++column)
            {
                if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
                Write(result, index++, (int)(column - offset), column, values[i * width + column]);
            }
        }
        FillTail(result, index * SparseMatrix.CellBytes, token);
    }

    private static void FillTail(Span<byte> result, int start, CancellationToken token)
    {
        for (int offset = start; offset < result.Length; offset += SparseMatrix.CellBytes)
        {
            if ((offset & 4095) == 0) token.ThrowIfCancellationRequested();
            Write(result, offset / SparseMatrix.CellBytes, -1, -1, 0);
        }
    }

    private static float Value(ReadOnlySpan<byte> data, int offset)
        => BinaryPrimitives.ReadSingleLittleEndian(data[(offset + 8)..]);

    private static void Transform(SparseMatrix op, ReadOnlySpan<byte> source, Span<byte> result, CancellationToken token)
    {
        const int stride = SparseMatrix.CellBytes;
        bool repeatRows = op.Action is ExpandRows or ExpandAll;
        bool repeatColumns = op.Action is ExpandColumns or ExpandAll;
        bool merge = op.Action is Coalesce or Softmax or LogSoftmax;
        int previousRow = -1, previousColumn = -1, count = 0;
        bool padding = false;
        for (int offset = 0; offset < source.Length; offset += stride)
        {
            if ((offset & 4095) == 0) token.ThrowIfCancellationRequested();
            int row = BinaryPrimitives.ReadInt32LittleEndian(source[offset..]);
            int column = BinaryPrimitives.ReadInt32LittleEndian(source[(offset + 4)..]);
            float value = Value(source, offset);
            if (row == -1 && column == -1 && BitConverter.SingleToInt32Bits(value) == 0)
            {
                padding = true;
                continue;
            }
            if (padding || row < 0 || column < 0 || row >= (repeatRows ? 1 : op.Rows) ||
                column >= (repeatColumns ? 1 : op.Columns) || !float.IsFinite(value)) throw Invalid();
            if (merge || op.Coalesced)
            {
                if (row < previousRow || row == previousRow && column < previousColumn) throw Invalid();
                if (row == previousRow && column == previousColumn)
                {
                    if (!merge) throw Invalid();
                    value += Value(result, --count * stride);
                }
                previousRow = row;
                previousColumn = column;
            }
            for (int i = 0; i < (repeatRows ? op.Rows : 1); ++i)
                for (int j = 0; j < (repeatColumns ? op.Columns : 1); ++j)
                {
                    if ((count & 4095) == 0) token.ThrowIfCancellationRequested();
                    Write(result, count++, row + i, column + j, value);
                }
        }
        int end = count * stride;
        FillTail(result, end, token);
        if (op.Action is Softmax or LogSoftmax)
            Normalize(result[..end], op.Action == LogSoftmax, token);
    }

    // Only stored values participate. A missing coordinate is not a zero logit.
    private static void Normalize(Span<byte> cells, bool log, CancellationToken token)
    {
        const int stride = SparseMatrix.CellBytes;
        for (int start = 0; start < cells.Length; )
        {
            float maximum = float.NegativeInfinity;
            int row = BinaryPrimitives.ReadInt32LittleEndian(cells[start..]), end = start;
            while (end < cells.Length && BinaryPrimitives.ReadInt32LittleEndian(cells[end..]) == row)
            {
                if ((end & 4095) == 0) token.ThrowIfCancellationRequested();
                maximum = MathF.Max(maximum, Value(cells, end));
                end += stride;
            }
            float sum = 0;
            for (int i = start; i < end; i += stride)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                float exponent = MathF.Exp(Value(cells, i) - maximum);
                sum += exponent;
                if (!log) BinaryPrimitives.WriteSingleLittleEndian(cells[(i + 8)..], exponent);
            }
            float divisor = log ? MathF.Log(sum) : sum;
            for (int i = start; i < end; i += stride)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                float value = Value(cells, i);
                float normalized = log ? (value - maximum) - divisor : value / divisor;
                if (!float.IsFinite(normalized)) throw Invalid();
                BinaryPrimitives.WriteSingleLittleEndian(cells[(i + 8)..], normalized);
            }
            start = end;
        }
    }
}
