using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.SparseAction;

namespace InfiniteGPU.Runtime;

internal static partial class SparseMatrixKernel
{
    // The sparse mean variant supplies one count port. The dense validator
    // also checks a second copy, so present the same immutable counts twice.
    private static EmbeddingBagGradientLayout Bag(SparseMatrix op, TensorSpec[] inputs) =>
        new(new EmbeddingBagAdjoint(op.Rows, true), [.. inputs, inputs[4]]);

    private static TensorSpec GradientShape(SparseMatrix op, TensorSpec[] inputs)
    {
        if (inputs[0].Type != ScalarType.Float32 || inputs[0].Dimensions is not [var m, var n] ||
            inputs[1].Type != ScalarType.Int64) throw Invalid();
        if (op.Action is GatherRows or GatherColumns)
        {
            if (m != op.Rows || n != op.Columns || inputs[1].Dimensions is not [var rows, var columns] ||
                inputs[2].Type != ScalarType.Float32 || !inputs[1].Dimensions.AsSpan().SequenceEqual(inputs[2].Dimensions.AsSpan()) ||
                (op.Action == GatherRows ? columns > n : rows > m)) throw Invalid();
            return new(ScalarType.UInt8, [checked(rows * columns), SparseMatrix.CellBytes]);
        }
        if (n != op.Columns || inputs[1].Dimensions is not [var count]) throw Invalid();
        if (op.Action == BagGrad) _ = Bag(op, inputs);
        else if (count != m) throw Invalid();
        return new(ScalarType.UInt8, [checked(count * n), SparseMatrix.CellBytes]);
    }

    private static void EncodeGradient(SparseMatrix op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        Span<byte> result, CancellationToken token)
    {
        var indices = MemoryMarshal.Cast<byte, long>(data[1].Span);
        if (op.Action is GatherRows or GatherColumns)
        {
            var grad = MemoryMarshal.Cast<byte, float>(data[2].Span);
            int width = (int)inputs[1].Dimensions[1];
            for (int i = 0; i < indices.Length; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                long row = op.Action == GatherRows ? indices[i] : i / width;
                long column = op.Action == GatherRows ? i % width : indices[i];
                if ((ulong)row >= (ulong)op.Rows || (ulong)column >= (ulong)op.Columns) throw Invalid();
                Write(result, i, (int)row, (int)column, grad[i]);
            }
            return;
        }
        var values = MemoryMarshal.Cast<byte, float>(data[0].Span);
        bool bag = op.Action == BagGrad;
        var owners = bag ? MemoryMarshal.Cast<byte, long>(data[3].Span) : default;
        var sizes = bag ? MemoryMarshal.Cast<byte, long>(data[4].Span) : default;
        if (bag)
            Bag(op, inputs).ValidateGrouping(data[3].Span, data[2].Span, data[4].Span, data[4].Span, token);
        int cell = 0;
        for (int i = 0; i < indices.Length; ++i)
        {
            if ((ulong)indices[i] >= (ulong)op.Rows) throw Invalid();
            int group = bag ? (int)owners[i] : i;
            float scale = bag ? 1f / sizes[group] : 1f;
            for (int j = 0; j < op.Columns; ++j)
            {
                if ((cell & 4095) == 0) token.ThrowIfCancellationRequested();
                Write(result, cell++, (int)indices[i], j, scale * values[group * op.Columns + j]);
            }
        }
    }
}
