using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Inference;

/// <summary>Validate both ONNX index layouts once, before rewriting names or planning allocations.</summary>
internal static class SparseTensorData
{
    internal static bool ValidateAndNormalize(SparseTensorProto sparse, CancellationToken token)
    {
        if (sparse.Values == null || sparse.Values.Dims is not [long count] ||
            sparse.Dims.Count == 0 || sparse.Dims.Any(d => d <= 0))
            throw OnnxFields.Malformed();
        _ = DenseTensorData.Inline(sparse.Values);
        long elements = TensorLayout.Elements(sparse.Dims.ToArray());
        if (count < 0 || count > elements) throw OnnxFields.Malformed();

        // For zero stored values ONNX allows omitting indices. Make that case explicit
        // so all consumers see the same tensor and the same serialized size.
        if (sparse.Indices == null)
        {
            if (count != 0) throw OnnxFields.Malformed();
            sparse.Indices = new TensorProto { DataType = 7, Dims = { 0 } };
            return true;
        }

        var indices = sparse.Indices;
        var shape = DenseTensorData.Inline(indices);
        if (shape.ElementType != 7 || shape.Dimensions.Length is < 1 or > 2 ||
            shape.Dimensions[0] != count ||
            shape.Dimensions.Length == 2 && shape.Dimensions[1] != sparse.Dims.Count)
            throw OnnxFields.Malformed();
        long previous = -1;
        int offset = 0;
        for (long i = 0; i < count; ++i)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            long position = 0;
            if (shape.Dimensions.Length == 1) position = Read(indices, offset++);
            else
            {
                foreach (long extent in sparse.Dims)
                {
                    long index = Read(indices, offset++);
                    if ((ulong)index >= (ulong)extent) throw OnnxFields.Malformed();
                    position = checked(position * extent + index);
                }
            }
            if (position <= previous || position >= elements) throw OnnxFields.Malformed();
            previous = position;
        }
        return false;
    }

    private static long Read(TensorProto tensor, int offset) => tensor.RawData.Length == 0
        ? tensor.Int64Data[offset]
        : BinaryPrimitives.ReadInt64LittleEndian(tensor.RawData.Span[checked(8 * offset)..]);

    /// <summary>Include the sparse input and the dense representation the runtime may construct.</summary>
    internal static (TensorLayout Layout, long Bytes) Measure(SparseTensorProto sparse)
    {
        var values = DenseTensorData.Inline(sparse.Values ?? throw OnnxFields.Malformed());
        var indices = DenseTensorData.Inline(sparse.Indices ?? throw OnnxFields.Malformed());
        var dense = new TensorLayout(values.ElementType, sparse.Dims.ToArray());
        return (dense, checked(dense.ByteCount + values.ByteCount + indices.ByteCount));
    }
}
