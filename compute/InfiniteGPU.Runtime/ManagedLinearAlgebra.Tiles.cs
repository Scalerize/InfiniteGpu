using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>PyTorch 2.10 CUTLASS 2:4 tiles. One 8 × 8 mask is four row-major
/// UInt16 words in the order upper left, upper right, lower left, lower right.</summary>
internal static partial class ManagedLinearAlgebra
{
    internal static void ApplyTiles(MatrixRoutine operation, MatrixLayout layout, ScalarType type,
        ReadOnlySpan<byte> raw, ReadOnlySpan<byte> bytes, Span<byte> first, Span<byte[]> extra, CancellationToken token)
    {
        int rows = layout.Rows, columns = layout.Columns;
        var source = MemoryMarshal.Cast<byte, ushort>(raw);
        var masks = MemoryMarshal.Cast<byte, ushort>(bytes);
        bool absolute = operation.Function == MatrixFunction.SparseAbsTile;
        bool choose = absolute || operation.Function == MatrixFunction.SparseTile;
        if (operation.Function == MatrixFunction.ApplyTileDense)
        {
            ApplyDenseMask(source, masks, MemoryMarshal.Cast<byte, ushort>(first), rows, columns, type, token);
            return;
        }

        // Port subsets can also be requested independently, e.g. after partitioning.
        int offset = operation.Projection;
        var values = At(0 - offset, first, extra);
        var words = choose ? At(1 - offset, first, extra) : default;
        var transposed = At((choose ? 2 : 1) - offset, first, extra);
        var inverse = At(3 - offset, first, extra);
        var bitmap = At(4 - offset, first, extra);
        words.Clear();
        inverse.Clear();
        Span<uint> order = choose ? stackalloc uint[16] : default;
        for (int row = 0; row < rows; row += 4)
        for (int column = 0; column < columns; column += 4)
        {
            if ((column & 1023) == 0) token.ThrowIfCancellationRequested();
            int address = ((row / 8) * (columns / 8) + column / 8) * 4 + ((row >> 1) & 2) + ((column >> 2) & 1);
            var tile = source[(row * columns + column)..];
            uint bits = choose ? SelectTile(tile, columns, type, absolute, order) : masks[address];
            ValidateMask(bits);
            if (!bitmap.IsEmpty) bitmap[address] = (ushort)bits;
            if (!values.IsEmpty || !words.IsEmpty)
                PackTile(tile, bits, row, column, columns, columns, false, values, words);
            if (!transposed.IsEmpty || !inverse.IsEmpty)
                PackTile(tile, bits, column, row, columns, rows, true, transposed, inverse);
        }

        static Span<ushort> At(int index, Span<byte> primary, Span<byte[]> others) =>
            MemoryMarshal.Cast<byte, ushort>(index == 0 ? primary :
                (uint)(index - 1) < (uint)others.Length ? others[index - 1].AsSpan() : Span<byte>.Empty);
    }

    private static uint SelectTile(ReadOnlySpan<ushort> tile, int stride, ScalarType type,
        bool absolute, Span<uint> order)
    {
        // For finite IEEE binary16 and bfloat16 values the magnitude is already
        // ordered as an unsigned integer. Preserve the actual input bits for packing.
        uint exponent = type == ScalarType.Float16 ? 0x7c00u : 0x7f80u;
        for (int i = 0; i < 16; ++i)
        {
            uint value = tile[(i >> 2) * stride + (i & 3)], magnitude = value & 0x7fff;
            if (magnitude >= exponent) throw Invalid();
            uint rank = !absolute && (value & 0x8000) != 0 ? 32768 - magnitude : 32768 + magnitude;
            order[i] = (rank << 4) | (uint)i;
        }
        order.Sort();
        uint mask = 0, rowCount = 0, columnCount = 0;
        for (int i = 15; i >= 0; --i)
        {
            if (i > 0 && order[i] >> 4 == order[i - 1] >> 4)
                throw new InvalidDataException("The selected tile algorithm requires distinct sort keys.");
            int position = (int)order[i] & 15, r = (position >> 2) * 2, c = (position & 3) * 2;
            if (((rowCount >> r) & 2) != 0 || ((columnCount >> c) & 2) != 0) continue;
            rowCount += 1u << r;
            columnCount += 1u << c;
            mask |= 1u << position;
        }
        return mask;
    }

    private static void ValidateMask(uint bits)
    {
        // Only the fully populated 2:4 case has two unambiguous metadata
        // positions in every row of the matrix and its transpose.
        for (int i = 0; i < 4; ++i)
            if (BitOperations.PopCount((bits >> (4 * i)) & 15) != 2 ||
                BitOperations.PopCount((bits >> i) & 0x1111) != 2)
                throw new InvalidDataException("Expected exactly two selections per row and column of a 4 × 4 tile.");
    }

    private static void PackTile(ReadOnlySpan<ushort> tile, uint bits, int row, int column, int stride,
        int width, bool transpose, Span<ushort> packed, Span<ushort> words)
    {
        for (int i = 0; i < 4; ++i)
        {
            uint selected = transpose ? (bits >> i) & 0x1111 : (bits >> (4 * i)) & 15;
            int first = BitOperations.TrailingZeroCount(selected), second = BitOperations.Log2(selected);
            if (transpose) { first >>= 2; second >>= 2; }
            int r = row + i;
            if (!packed.IsEmpty)
            {
                int location = r * (width / 2) + column / 2;
                packed[location] = tile[transpose ? first * stride + i : i * stride + first];
                packed[location + 1] = tile[transpose ? second * stride + i : i * stride + second];
            }
            if (words.IsEmpty) continue;
            // Each Int16 records four nibbles. Row-interleave 4, then 2 × 2
            // swizzle and the public [rows, 2, columns / 32] permutation.
            int word = column / 16;
            int y = (r & ~31) + (r & 7) * 4 + ((r >> 3) & 2) + (word & 1);
            int index = (y * 2 + ((r >> 3) & 1)) * (width / 32) + word / 2;
            words[index] |= (ushort)((first | (second << 2)) << (column & 15));
        }
    }

    private static class DenseTileMask
    {
        internal static readonly Vector128<ushort>[] Table = Enumerable.Range(0, 256).Select(Create).ToArray();

        private static Vector128<ushort> Create(int index)
        {
            ushort Lane(int bit) => (index & (1 << bit)) != 0 ? ushort.MaxValue : (ushort)0x8000;
            return Vector128.Create(Lane(0), Lane(1), Lane(2), Lane(3), Lane(4), Lane(5), Lane(6), Lane(7));
        }
    }

    private static void ApplyDenseMask(ReadOnlySpan<ushort> source, ReadOnlySpan<ushort> masks,
        Span<ushort> result, int rows, int columns, ScalarType type, CancellationToken token)
    {
        ushort exponent = type == ScalarType.Float16 ? (ushort)0x7c00 : (ushort)0x7f80;
        for (int y = 0; y < rows; y += 4)
        for (int x = 0; x < columns; x += 8)
        {
            if ((x & 1023) == 0) token.ThrowIfCancellationRequested();
            int address = ((y / 8) * (columns / 8) + x / 8) * 4 + ((y >> 1) & 2);
            uint left = masks[address], right = masks[address + 1];
            ValidateMask(left);
            ValidateMask(right);
            for (int i = 0; i < 4; ++i)
            {
                int bits = (int)(((right & 15) << 4) | (left & 15));
                left >>= 4;
                right >>= 4;
                int index = (y + i) * columns + x;
                // CUDA multiplies by zero, so a dropped negative lane remains -0.
                if (Vector128.IsHardwareAccelerated)
                {
                    var vector = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(source), (nuint)index);
                    var upper = Vector128.Create(exponent);
                    if (Vector128.EqualsAny(vector & upper, upper)) throw Invalid();
                    (vector & DenseTileMask.Table[bits]).StoreUnsafe(ref MemoryMarshal.GetReference(result), (nuint)index);
                    continue;
                }
                for (int lane = 0; lane < 8; ++lane)
                {
                    ushort value = source[index + lane];
                    if ((value & exponent) == exponent) throw Invalid();
                    result[index + lane] = (bits & (1 << lane)) != 0 ? value : (ushort)(value & 0x8000);
                }
            }
        }
    }
}

