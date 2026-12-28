using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.SparseIndexFunction;

namespace InfiniteGPU.Runtime;

internal static class SparseIndexKernel
{
    internal static TensorSpec Shape(SparseIndexTransform operation, TensorSpec[] inputs)
    {
        if (!operation.Accepts(inputs.Length)) throw Invalid();
        var dims = inputs[0].Dimensions.AsSpan();
        var type = operation.Int32 ? ScalarType.Int32 : ScalarType.Int64;
        switch (operation.Function)
        {
            case CompressRows:
                if (!IndexVector(inputs[0])) throw Invalid();
                return new(type, [operation.Extent + 1L]);
            case ExpandRows:
                if (!IndexVector(inputs[0]) || !IndexVector(inputs[1]) ||
                    inputs[0].Type != inputs[1].Type || dims[0] < 2) throw Invalid();
                return new(type, [2, inputs[1].Dimensions[0]]);
            case Strides:
            case Offsets:
                if (inputs[0].Type != ScalarType.Int64 || dims.Length != 2 || dims[1] > 8) throw Invalid();
                return operation.Function == Strides ? inputs[0] : new(ScalarType.Int64, [dims[0]]);
            default:
                if (inputs[0].Type != ScalarType.Float32 || !IndexVector(inputs[1]) ||
                    inputs[1].Dimensions[0] < 2) throw Invalid();
                long batch = inputs[1].Dimensions[0] - 1;
                return operation.Function switch
                {
                    Pad when dims.Length is >= 1 and <= 7 => new(ScalarType.Float32,
                        [batch, operation.Extent, .. dims[1..]]),
                    RemovePadding when dims.Length is >= 2 and <= 8 && dims[0] == batch =>
                        new(ScalarType.Float32, [operation.Extent, .. dims[2..]]),
                    _ => throw Invalid()
                };
        }

        static bool IndexVector(TensorSpec spec) => spec.Dimensions.Length == 1 &&
            spec.Type is ScalarType.Int32 or ScalarType.Int64;
    }

    internal static void Run(SparseIndexTransform op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Span<byte> result, CancellationToken token)
    {
        if (!Shape(op, inputs).Matches(output)) throw Invalid();
        if (op.Function is Pad or RemovePadding)
        {
            CopyRows(op, inputs, data, result, token);
            return;
        }
        if (op.Function is Strides or Offsets)
        {
            var sizes = MemoryMarshal.Cast<byte, long>(data[0].Span);
            var dst = MemoryMarshal.Cast<byte, long>(result);
            int rank = (int)inputs[0].Dimensions[1];
            long offset = 0;
            for (int i = 0; i < sizes.Length; i += rank)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                if (op.Function == Offsets) dst[i / rank] = offset;
                long stride = 1;
                for (int j = rank - 1; j >= 0; --j)
                {
                    if (op.Function == Strides) dst[i + j] = stride;
                    if (sizes[i + j] <= 0 || sizes[i + j] > int.MaxValue / stride) throw Invalid();
                    stride *= sizes[i + j];
                }
                offset += stride;
                if (offset > int.MaxValue) throw Invalid();
            }
            return;
        }
        var indices = new IndexReader(inputs[0], data[0].Span);
        var small = MemoryMarshal.Cast<byte, int>(result);
        var large = MemoryMarshal.Cast<byte, long>(result);
        if (op.Function == CompressRows)
        {
            int cursor = 0;
            for (int i = 0; i <= indices.Count; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                long row = i == indices.Count ? op.Extent : indices[i];
                if (row < 0 || row < cursor - 1 || row >= op.Extent && i != indices.Count) throw Invalid();
                while (cursor <= row)
                {
                    if ((cursor & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (op.Int32) small[cursor++] = i;
                    else large[cursor++] = i;
                }
            }
            return;
        }

        var columns = new IndexReader(inputs[1], data[1].Span);
        int width = columns.Count;
        if (indices[0] != 0 || indices[indices.Count - 1] != width) throw Invalid();
        int columnOffset = op.Transpose ? 0 : width;
        int rowOffset = width - columnOffset;
        int start = 0;
        for (int row = 0; row + 1 < indices.Count; ++row)
        {
            if ((row & 4095) == 0) token.ThrowIfCancellationRequested();
            long end = indices[row + 1];
            if (end < start || end > width) throw Invalid();
            for (; start < end; ++start)
            {
                if ((start & 4095) == 0) token.ThrowIfCancellationRequested();
                long column = columns[start];
                if (column is < 0 or > int.MaxValue) throw Invalid();
                if (op.Int32)
                {
                    small[rowOffset + start] = row;
                    small[columnOffset + start] = (int)column;
                }
                else
                {
                    large[rowOffset + start] = row;
                    large[columnOffset + start] = column;
                }
            }
        }
    }

    private static void CopyRows(SparseIndexTransform op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        Span<byte> result, CancellationToken token)
    {
        var offsets = new IndexReader(inputs[1], data[1].Span);
        bool pad = op.Function == Pad;
        int total = pad ? (int)inputs[0].Dimensions[0] : op.Extent;
        int width = pad ? op.Extent : (int)inputs[0].Dimensions[1];
        if (offsets[0] != 0 || offsets[offsets.Count - 1] != total) throw Invalid();
        int bytes = (pad ? data[0].Length : result.Length) / total;
        int start = 0;
        for (int row = 0; row + 1 < offsets.Count; ++row)
        {
            token.ThrowIfCancellationRequested();
            long end = offsets[row + 1];
            if (end < start || end > total || !pad && end - start > width) throw Invalid();
            int length = Math.Min((int)end - start, width) * bytes;
            int flat = start * bytes, dense = row * width * bytes;
            var source = data[0].Span.Slice(pad ? flat : dense, length);
            var destination = result.Slice(pad ? dense : flat, length);
            for (int i = 0; i < length; )
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(length - i, 64 * 1024);
                source.Slice(i, count).CopyTo(destination[i..]);
                i += count;
            }
            if (pad)
                for (int i = length; i < width * bytes; )
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(width * bytes - i, 64 * 1024);
                    MemoryMarshal.Cast<byte, float>(result.Slice(dense + i, count)).Fill(op.Padding);
                    i += count;
                }
            start = (int)end;
        }
    }

    internal readonly ref struct IndexReader
    {
        private readonly ReadOnlySpan<int> _small;
        private readonly ReadOnlySpan<long> _large;
        public int Count => _small.IsEmpty ? _large.Length : _small.Length;
        public long this[int index] => _small.IsEmpty ? _large[index] : _small[index];

        public IndexReader(TensorSpec spec, ReadOnlySpan<byte> bytes)
        {
            _small = spec.Type == ScalarType.Int32 ? MemoryMarshal.Cast<byte, int>(bytes) : default;
            _large = spec.Type == ScalarType.Int64 ? MemoryMarshal.Cast<byte, long>(bytes) : default;
        }
    }

    private static InvalidDataException Invalid() => new("Invalid row index, stride or ragged boundary.");
}
