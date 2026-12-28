using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.SparseAction;

namespace InfiniteGPU.Runtime;

internal static partial class SparseMatrixKernel
{
    // Only the constructor's own cells are eligible. No dense materialization,
    // implicit sorting, unique reduction or second list of compressed pointers.
    private static void ProjectField(SparseMatrix op, ReadOnlySpan<byte> cells, Span<byte> output, CancellationToken token)
    {
        int count = cells.Length / Stride;
        var positions = MemoryMarshal.Cast<byte, long>(output);
        var values = MemoryMarshal.Cast<byte, float>(output);
        bool csc = op.Storage == SparseStorage.Csc;
        int previous = -1, last = -1, cursor = 0;
        for (int i = 0; i < count; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int offset = i * Stride;
            int row = Row(cells, offset), col = Column(cells, offset);
            if ((uint)row >= op.Rows || (uint)col >= op.Columns) throw Invalid();
            int major = csc ? col : row, minor = csc ? row : col;
            if ((op.Storage != SparseStorage.Coo || op.Coalesced) &&
                (major < previous || major == previous && minor <= last)) throw Invalid();
            previous = major;
            last = minor;
            switch (op.Action)
            {
                case StoredCoordinates:
                    positions[i] = row;
                    positions[count + i] = col;
                    break;
                case StoredIndices: positions[i] = minor; break;
                case StoredOffsets: FillTo(positions, ref cursor, major + 1, i, token); break;
                case StoredValues: values[i] = Value(cells, offset); break;
                default: throw Invalid();
            }
        }
        if (op.Action == StoredOffsets) FillTo(positions, ref cursor, positions.Length, count, token);

        static void FillTo(Span<long> positions, ref int cursor, int end, int value, CancellationToken token)
        {
            while (cursor < end)
            {
                token.ThrowIfCancellationRequested();
                int stop = Math.Min(end, cursor + 8192);
                positions[cursor..stop].Fill(value);
                cursor = stop;
            }
        }
    }
}
