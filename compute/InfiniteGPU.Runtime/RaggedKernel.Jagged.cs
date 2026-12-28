using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.RaggedAction;

namespace InfiniteGPU.Runtime;

internal static partial class RaggedKernel
{
    // One jagged dimension. The private anchor materializes checked segment
    // lengths, not a Python object, pointer, symbolic size or external dtype.
    private static TensorSpec JaggedShape(RaggedBatch op, TensorSpec[] inputs)
    {
        var offsets = new TensorSpec(ScalarType.Int64, [op.Batch + 1L]);
        var lengths = new TensorSpec(ScalarType.Int64, [op.Batch]);
        var anchor = new TensorSpec(ScalarType.UInt8, [(op.Batch + 1L) * sizeof(int)]);
        if (op.Action == JaggedAnchor) return inputs[0].Matches(offsets) ? anchor : throw Invalid();
        var packed = new TensorSpec(ScalarType.UInt8, [anchor.Bytes + op.Capacity * sizeof(float)]);
        var values = new TensorSpec(ScalarType.Float32, [op.Capacity / op.Width, op.Width]);
        if (op.AssemblesJagged)
        {
            if (!inputs[1].Matches(offsets) || !inputs[2].Matches(anchor) ||
                op.Action == JaggedLengthsView && !inputs[3].Matches(lengths)) throw Invalid();
            var source = op.Action == JaggedPadded
                ? SparseIndexKernel.Shape(RemovePadding(op), inputs[..2]) : inputs[0];
            return source.Matches(values) ? packed : throw Invalid();
        }
        if (!inputs[0].Matches(packed)) throw Invalid();
        return op.Action switch
        {
            JaggedLengths => lengths,
            JaggedOffsets => offsets,
            JaggedValues => values,
            _ => throw Invalid()
        };
    }

    private static SparseIndexTransform RemovePadding(RaggedBatch op) =>
        new(SparseIndexFunction.RemovePadding, op.Capacity / op.Width);

    private static void Jagged(RaggedBatch op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data, Span<byte> result,
        CancellationToken token)
    {
        int bytes = checked((op.Batch + 1) * sizeof(int));
        if (op.Action == JaggedAnchor)
        {
            var offsets = Longs(data[0]);
            var packed = MemoryMarshal.Cast<byte, int>(result);
            if (offsets[0] != 0 || offsets[^1] is < 1 or > int.MaxValue) throw Invalid();
            packed[0] = (int)offsets[^1];
            for (int i = 0; i < op.Batch; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                if (offsets[i + 1] < offsets[i] || offsets[i + 1] > offsets[^1]) throw Invalid();
                packed[i + 1] = (int)(offsets[i + 1] - offsets[i]);
            }
            return;
        }

        var source = data[op.PackedInput].Span;
        var header = MemoryMarshal.Cast<byte, int>(source[..bytes]);
        if (header[0] != op.Capacity / op.Width) throw Invalid();
        var metadata = op.Action is JaggedLengths or JaggedOffsets ? MemoryMarshal.Cast<byte, long>(result) : default;
        var indices = op.AssemblesJagged ? Longs(data[1]) : default;
        var lengths = op.Action == JaggedLengthsView ? Longs(data[3]) : default;
        int cursor = 0;
        if (op.Action == JaggedOffsets) metadata[0] = 0;
        if (!indices.IsEmpty && indices[0] != 0) throw Invalid();
        for (int i = 0; i < op.Batch; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int rows = header[i + 1];
            if ((uint)rows > header[0] - cursor || !lengths.IsEmpty && lengths[i] != rows) throw Invalid();
            cursor += rows;
            if (!indices.IsEmpty && indices[i + 1] != cursor) throw Invalid();
            if (op.Action == JaggedLengths) metadata[i] = rows;
            if (op.Action == JaggedOffsets) metadata[i + 1] = cursor;
        }
        if (cursor != header[0]) throw Invalid();
        if (!metadata.IsEmpty) return;

        if (op.AssemblesJagged)
        {
            source.CopyTo(result);
            result = result[bytes..];
            if (op.Action == JaggedPadded)
            {
                var values = new TensorSpec(ScalarType.Float32, [cursor, op.Width]);
                SparseIndexKernel.Run(RemovePadding(op), inputs[..2], data[..2], values, result, token);
                return;
            }
            source = data[0].Span;
        }
        else source = source[bytes..];
        while (!source.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int chunk = Math.Min(64 << 10, source.Length);
            source[..chunk].CopyTo(result);
            source = source[chunk..];
            result = result[chunk..];
        }
    }
}
