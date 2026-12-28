using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    // PyTorch 2.10 CUTLASS int8 format, eight ordered pairs per 32-bit word.
    // Reorder 16-row groups and then use the two-column interleaved layout.
    private static int MetaWord(int row, int block, int rows) =>
        (block & ~1) * rows + (row & ~15) * 2 + (row & 7) * 4 + (block & 1) * 2 + ((row >> 3) & 1);

    private static int Occupied(ReadOnlySpan<sbyte> group)
    {
        int mask = (group[0] == 0 ? 0 : 1) | (group[1] == 0 ? 0 : 2) |
            (group[2] == 0 ? 0 : 4) | (group[3] == 0 ? 0 : 8);
        if (BitOperations.PopCount((uint)mask) != 2)
            throw new InvalidDataException("A structured group must have exactly two nonzero lanes.");
        return BitOperations.TrailingZeroCount((uint)mask) | BitOperations.Log2((uint)mask) << 2;
    }

    internal static void ValidateStructured(ReadOnlySpan<sbyte> source, CancellationToken token)
    {
        if (source.IsEmpty || source.Length % 4 != 0) throw Invalid();
        for (int i = 0; i < source.Length; i += 4)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            _ = Occupied(source.Slice(i, 4));
        }
    }

    private static void Structured(MatrixRoutine op, MatrixLayout layout, ReadOnlyMemory<byte>[] data,
        Span<byte> destination, CancellationToken token)
    {
        int m = layout.Rows, k = layout.Columns, n = layout.Width;
        var a = MemoryMarshal.Cast<byte, sbyte>(data[0].Span);
        if (op.Function == MatrixFunction.PackStructured)
        {
            var values = MemoryMarshal.Cast<byte, sbyte>(destination);
            var indices = MemoryMarshal.Cast<byte, uint>(destination);
            for (int i = 0; i < m; ++i)
            {
                token.ThrowIfCancellationRequested();
                for (int p = 0; p < k; p += 32)
                {
                    uint word = 0;
                    for (int lane = 0; lane < 32; lane += 4)
                    {
                        int offset = i * k + p + lane;
                        int pair = Occupied(a.Slice(offset, 4));
                        if (op.Projection == 0)
                        {
                            values[offset / 2] = a[offset + (pair & 3)];
                            values[offset / 2 + 1] = a[offset + (pair >> 2)];
                        }
                        else word |= (uint)pair << lane;
                    }
                    if (op.Projection == 1) indices[MetaWord(i, p / 32, m)] = word;
                }
            }
            return;
        }

        bool paired = op.Function == MatrixFunction.PairedStructuredProduct;
        bool linear = op.Function == MatrixFunction.StructuredLinear;
        ReadOnlySpan<uint> meta = paired ? [] : MemoryMarshal.Cast<byte, uint>(data[1].Span);
        var b = MemoryMarshal.Cast<byte, sbyte>(data[paired ? 1 : 2].Span);
        ReadOnlySpan<int> bias = data.Length == 4 ? MemoryMarshal.Cast<byte, int>(data[3].Span) : [];
        var output = MemoryMarshal.Cast<byte, int>(destination);
        // Linear consumes [N,K]. Transpose a bounded panel once for all M rows.
        // Ordinary products consume [K,N] directly and need no scratch.
        int tile = linear ? Math.Min(n, MatrixLayout.StructuredTile) : n;
        Span<sbyte> panel = linear ? GC.AllocateUninitializedArray<sbyte>(tile * k) : [];
        Span<int> scratch = linear ? GC.AllocateUninitializedArray<int>(tile) : [];
        for (int start = 0; start < n; start += tile)
        {
            int width = Math.Min(tile, n - start);
            if (linear)
                for (int p = 0; p < k; ++p)
                {
                    if ((p & 255) == 0) token.ThrowIfCancellationRequested();
                    for (int j = 0; j < width; ++j) panel[p * width + j] = b[(start + j) * k + p];
                }
            ReadOnlySpan<sbyte> other = linear ? panel : b;
            for (int i = 0; i < m; ++i)
            {
                token.ThrowIfCancellationRequested();
                var row = linear ? scratch[..width] : output.Slice(i * width, width);
                row.Clear();
                for (int p = 0; p < k; p += 32)
                {
                    uint word = paired ? 0 : meta[MetaWord(i, p / 32, m)];
                    for (int lane = 0; lane < 32; lane += 4)
                    {
                        int offset = i * k + p + lane;
                        // cuSPARSELt's opaque storage is never loaded. Only a
                        // matched producer and consumer can select this path.
                        int pair = paired ? Occupied(a.Slice(offset, 4)) : (int)(word >> lane) & 15;
                        int first = pair & 3, second = pair >> 2;
                        if (first >= second) throw new InvalidDataException("Invalid 2:4 metadata.");
                        IntegerRow(a[paired ? offset + first : offset / 2],
                            other.Slice((p + lane + first) * width, width), row, token);
                        IntegerRow(a[paired ? offset + second : offset / 2 + 1],
                            other.Slice((p + lane + second) * width, width), row, token);
                    }
                }
                if (!bias.IsEmpty)
                    for (int j = 0; j < width; ++j)
                    {
                        if ((j & 4095) == 0) token.ThrowIfCancellationRequested();
                        row[j] = checked(row[j] + bias[i]);
                    }
                if (linear)
                    for (int j = 0; j < width; ++j) output[(start + j) * m + i] = row[j];
            }
        }
    }
}
