using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class SparseMatrixKernel
{
    // ATen returns a record position, not a column number. Validate the
    // selected entry against the exact operands before applying its adjoint.
    private static void ExtremeAdjoint(SparseMatrix op, int width, ReadOnlyMemory<byte>[] data,
        Span<byte> result, CancellationToken token)
    {
        ReadOnlySpan<byte> cells = data[0].Span;
        var upstream = MemoryMarshal.Cast<byte, float>(data[1].Span);
        var other = MemoryMarshal.Cast<byte, float>(data[2].Span);
        var indices = MemoryMarshal.Cast<byte, long>(data[3].Span);
        var output = MemoryMarshal.Cast<byte, float>(result);
        int length = OrderedLength(cells, op.Rows, op.Columns, token);
        if (length != cells.Length) throw Invalid();
        int none = length / Stride;
        output.Clear();
        int end = 0;
        for (int row = 0; row < op.Rows; ++row)
        {
            token.ThrowIfCancellationRequested();
            int start = end;
            while (end < length && Row(cells, end) == row)
            {
                if ((end & 4095) == 0) token.ThrowIfCancellationRequested();
                end += Stride;
            }
            for (int k = 0; k < width; ++k)
            {
                if ((k & 4095) == 0) token.ThrowIfCancellationRequested();
                int index = row * width + k;
                long winner = indices[index];
                if (!float.IsFinite(upstream[index])) throw Invalid();
                if (start == end)
                {
                    if (winner != none) throw Invalid();
                    continue;
                }
                if (winner < start / Stride || winner >= end / Stride) throw Invalid();
                int record = checked((int)winner * Stride);
                int dst = Column(cells, record) * width + k;
                float scale = Value(cells, record);
                float best = other[dst] * scale;
                if (!float.IsFinite(best)) throw Invalid();
                for (int offset = start; offset < end; offset += Stride)
                {
                    if ((offset & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (offset == record) continue;
                    float value = other[Column(cells, offset) * width + k] * Value(cells, offset);
                    // Equal extrema do not prove a unique subgradient.
                    if (!float.IsFinite(value) ||
                        (op.Action == SparseAction.MaximumAdjoint ? value >= best : value <= best)) throw Invalid();
                }
                float total = output[dst] + scale * upstream[index];
                if (!float.IsFinite(total)) throw Invalid();
                output[dst] = total;
            }
        }
        if (end != length) throw Invalid();
    }
}

