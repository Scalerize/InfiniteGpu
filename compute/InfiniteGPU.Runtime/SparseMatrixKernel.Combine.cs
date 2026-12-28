using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.SparseAction;

namespace InfiniteGPU.Runtime;

internal static partial class SparseMatrixKernel
{
    private const int Stride = SparseMatrix.CellBytes;

    private static int Row(ReadOnlySpan<byte> records, int offset)
        => BinaryPrimitives.ReadInt32LittleEndian(records[offset..]);

    private static int Column(ReadOnlySpan<byte> records, int offset)
        => BinaryPrimitives.ReadInt32LittleEndian(records[(offset + 4)..]);

    private static long Key(ReadOnlySpan<byte> cells, int offset)
        => ((long)Row(cells, offset) << 32) | (uint)Column(cells, offset);

    private static int OrderedLength(ReadOnlySpan<byte> cells, int rows, int columns, CancellationToken token)
    {
        long prior = -1;
        int length = cells.Length;
        for (int i = 0; i < cells.Length; i += Stride)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            long key = Key(cells, i);
            float value = Value(cells, i);
            if (key == -1 && BitConverter.SingleToInt32Bits(value) == 0)
            {
                length = Math.Min(length, i);
                continue;
            }
            if (i >= length || key <= prior || (uint)Row(cells, i) >= rows ||
                (uint)Column(cells, i) >= columns || !float.IsFinite(value)) throw Invalid();
            prior = key;
        }
        return length;
    }

    private static void Combine(SparseMatrix op, ReadOnlyMemory<byte>[] data, Span<byte> result, CancellationToken token)
    {
        var a = data[0].Span;
        var b = data[1].Span;
        a = a[..OrderedLength(a, op.Rows, op.Action == SparseProduct ? op.SourceColumns : op.Columns, token)];
        b = b[..OrderedLength(b, op.Action == SparseProduct ? op.SourceColumns : op.Rows,
            op.Action == SparseAddProduct ? op.SourceColumns : op.Columns, token)];
        switch (op.Action)
        {
            case SparseProduct:
            case SparseAddProduct:
                Multiply(op, a, b, op.Action == SparseAddProduct ? data[2].Span : default, result, token);
                return;
            case SoftmaxGradient:
            case LogSoftmaxGradient:
                var source = data[2].Span;
                source = source[..OrderedLength(source, op.Rows, op.Columns, token)];
                RowGradient(op.Action == LogSoftmaxGradient, a, b, source, result, token);
                break;
            case Copy:
            case ResizeLike:
                if (op.Action == Copy) a = b;
                for (int i = 0; i < a.Length; )
                {
                    token.ThrowIfCancellationRequested();
                    int chunk = Math.Min(a.Length - i, 4096 * Stride);
                    a.Slice(i, chunk).CopyTo(result[i..]);
                    i += chunk;
                }
                break;
            case ProjectMask:
                int cursor = 0;
                for (int i = 0; i < a.Length; i += Stride)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    long key = Key(a, i);
                    while (cursor < b.Length && Key(b, cursor) < key)
                    {
                        if ((cursor & 4095) == 0) token.ThrowIfCancellationRequested();
                        cursor += Stride;
                    }
                    Write(result, i / Stride, Row(a, i), Column(a, i),
                        cursor < b.Length && Key(b, cursor) == key ? Value(a, i) : 0);
                }
                break;
            default: throw Invalid();
        }
        FillTail(result, a.Length, token);
    }

    // All three patterns must match. Do not silently interpret an absent
    // gradient or an absent logit as a stored value.
    private static void RowGradient(bool log, ReadOnlySpan<byte> gradient, ReadOnlySpan<byte> output,
        ReadOnlySpan<byte> input, Span<byte> result, CancellationToken token)
    {
        if (gradient.Length != output.Length || output.Length != input.Length) throw Invalid();
        for (int start = 0; start < gradient.Length; )
        {
            int row = Row(gradient, start), end = start;
            float dot = 0;
            while (end < gradient.Length && Row(gradient, end) == row)
            {
                if ((end & 4095) == 0) token.ThrowIfCancellationRequested();
                long key = Key(gradient, end);
                if (key != Key(output, end) || key != Key(input, end)) throw Invalid();
                float upstream = Value(gradient, end);
                dot += log ? upstream : upstream * Value(output, end);
                end += Stride;
            }
            for (int i = start; i < end; i += Stride)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                float upstream = Value(gradient, i), y = Value(output, i);
                float derivative = log ? upstream - MathF.Exp(y) * dot : y * (upstream - dot);
                Write(result, i / Stride, row, Column(gradient, i), derivative);
            }
            start = end;
        }
    }

    private static void Multiply(SparseMatrix op, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b,
        ReadOnlySpan<byte> right, Span<byte> result, CancellationToken token)
    {
        int n = op.Columns;
        var values = MemoryMarshal.Cast<byte, float>(result)[..checked(op.Rows * n)];
        values.Clear();
        if (op.Action == SparseAddProduct)
        {
            for (int i = 0; i < a.Length; i += Stride)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                values[Row(a, i) * n + Column(a, i)] = Value(a, i) * op.Beta;
            }
            var matrix = MemoryMarshal.Cast<byte, float>(right);
            for (int i = 0; i < b.Length; i += Stride)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var row = values.Slice(Row(b, i) * n, n);
                var other = matrix.Slice(Column(b, i) * n, n);
                float weight = Value(b, i) * op.Alpha;
                int j = 0;
                if (Vector.IsHardwareAccelerated)
                    for (; j <= n - Vector<float>.Count; j += Vector<float>.Count)
                    {
                        if ((j & 4095) == 0) token.ThrowIfCancellationRequested();
                        (new Vector<float>(row[j..]) + weight * new Vector<float>(other[j..])).CopyTo(row[j..]);
                    }
                for (; j < n; ++j)
                {
                    if ((j & 4095) == 0) token.ThrowIfCancellationRequested();
                    row[j] += weight * other[j];
                }
            }
        }
        else
        {
            for (int i = 0; i < a.Length; i += Stride)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                int left = 0, upper = b.Length / Stride, row = Column(a, i);
                while (left < upper)
                {
                    int mid = (left + upper) >> 1;
                    if (Row(b, mid * Stride) < row) left = mid + 1;
                    else upper = mid;
                }
                int position = Row(a, i) * n;
                float weight = Value(a, i);
                for (int j = left * Stride; j < b.Length && Row(b, j) == row; j += Stride)
                {
                    if ((j & 4095) == 0) token.ThrowIfCancellationRequested();
                    values[position + Column(b, j)] += weight * Value(b, j);
                }
            }
        }
        for (int i = values.Length - 1; i >= 0; --i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            Write(result, i, i / n, i % n, values[i]);
        }
    }
}
