using System.Buffers.Binary;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.SparseAction;

namespace InfiniteGPU.Runtime;

internal static partial class SparseMatrixKernel
{
    // All projections keep the input pattern except reductions, which retain
    // one record per nonempty row. A missing row densifies to zero even for prod.
    private static void ProjectValues(SparseMatrix op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        Span<byte> result, CancellationToken token)
    {
        const int stride = SparseMatrix.CellBytes;
        var source = data[op.MatrixSlot].Span;
        bool reduce = op.Action is SumRows or ProductRows;
        int width = reduce ? op.SourceColumns : op.Columns;
        var dense = MemoryMarshal.Cast<byte, float>(data[0].Span);
        var left = op.Action == SampledProduct ? MemoryMarshal.Cast<byte, float>(data[1].Span) : default;
        var right = op.Action == SampledProduct ? MemoryMarshal.Cast<byte, float>(data[2].Span) : default;
        int terms = op.Action == SampledProduct ? (int)inputs[1].Dimensions[1] : 0;
        int priorRow = -1, priorColumn = -1, count = 0;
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
            if (padding || (uint)row >= op.Rows || (uint)column >= width ||
                row < priorRow || row == priorRow && column <= priorColumn || !float.IsFinite(value)) throw Invalid();
            if (reduce)
            {
                if (row == priorRow)
                {
                    float prior = Value(result, --count * stride);
                    value = op.Action == SumRows ? prior + value : prior * value;
                }
            }
            else if (op.Action == SampledProduct)
            {
                float sum = 0;
                for (int k = 0; k < terms; ++k)
                {
                    if ((k & 4095) == 0) token.ThrowIfCancellationRequested();
                    sum += left[row * terms + k] * right[k * width + column];
                }
                value = op.Alpha * sum + op.Beta * value;
            }
            else value = dense[op.Action == SumBackward ? 0 : row * width + column];
            Write(result, count++, row, reduce ? 0 : column, value);
            priorRow = row;
            priorColumn = column;
        }
        FillTail(result, count * stride, token);
    }
}
