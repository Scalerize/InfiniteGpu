using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Inference;

/// <summary>Validate inline tensor storage before reading a bounded shape value.</summary>
internal static class DenseTensorData
{
    public static TensorLayout Inline(TensorProto tensor)
    {
        if (tensor.ExternalData.Count > 0 || tensor.DataLocation != TensorProto.Types.DataLocation.Default ||
            tensor.Segment is not null)
            throw new NotSupportedException("External or segmented tensor outside a supported dense initializer.");
        var shape = tensor.Dims.ToArray();
        long count = TensorLayout.Elements(shape);
        long byteLength = TensorLayout.Bytes(tensor.DataType, count);
        if (tensor.RawData.Length != 0)
        {
            if (TypedCount(tensor) != 0 || tensor.RawData.Length != byteLength)
                throw new InvalidDataException("Raw tensor size disagrees with its type or shape.");
        }
        else
        {
            long expected = tensor.DataType switch
            {
                14 or 15 => checked(count * 2),
                21 or 22 or 23 or 25 or 26 => byteLength,
                _ => count
            };
            long stored = tensor.DataType switch
            {
                1 or 14 => tensor.FloatData.Count,
                7 => tensor.Int64Data.Count,
                11 or 15 => tensor.DoubleData.Count,
                12 or 13 => tensor.Uint64Data.Count,
                _ => tensor.Int32Data.Count
            };
            if (stored != expected || stored != TypedCount(tensor))
                throw new InvalidDataException("Typed tensor size disagrees with its type or shape.");
            // ONNX int32_data carries one byte per entry for FP8 or packed integers.
            if (LowPrecision.IsInternal(tensor.DataType) && tensor.Int32Data.Any(static n => (uint)n > byte.MaxValue))
                throw new InvalidDataException("Low-precision int32_data must contain byte values.");
        }
        return new(tensor.DataType, shape, ReadIntegers(tensor), ReadReals(tensor))
            { Regions = RegionBounds.Inspect(tensor) };
    }

    // Normalize protobuf's packed numeric fields to fixed-width raw_data.
    // Both the byte stride and the number of packed lanes are independent of their values.
    internal static void CopyTyped(TensorProto source, long offset, Span<byte> destination, CancellationToken token)
    {
        int size = (int)TensorLayout.Bytes(source.DataType, 1);
        int index = checked((int)(offset / size));
        for (; !destination.IsEmpty; destination = destination[size..], index++)
        {
            if ((index & 16383) == 0) token.ThrowIfCancellationRequested();
            switch (source.DataType)
            {
                case 1: BinaryPrimitives.WriteSingleLittleEndian(destination, source.FloatData[index]); break;
                case 2 or 3 or 9: destination[0] = unchecked((byte)source.Int32Data[index]); break;
                case var type when LowPrecision.IsInternal(type):
                    destination[0] = checked((byte)source.Int32Data[index]);
                    break;
                case 4 or 5 or 10 or 16:
                    BinaryPrimitives.WriteUInt16LittleEndian(destination, unchecked((ushort)source.Int32Data[index]));
                    break;
                case 6: BinaryPrimitives.WriteInt32LittleEndian(destination, source.Int32Data[index]); break;
                case 7: BinaryPrimitives.WriteInt64LittleEndian(destination, source.Int64Data[index]); break;
                case 11: BinaryPrimitives.WriteDoubleLittleEndian(destination, source.DoubleData[index]); break;
                case 12: BinaryPrimitives.WriteUInt32LittleEndian(destination, unchecked((uint)source.Uint64Data[index])); break;
                case 13: BinaryPrimitives.WriteUInt64LittleEndian(destination, source.Uint64Data[index]); break;
                default: throw new NotSupportedException("Unsupported ONNX initializer type.");
            }
        }
    }

    internal static long TypedCount(TensorProto t) => (long)t.FloatData.Count + t.Int32Data.Count +
        t.StringData.Count + t.Int64Data.Count + t.DoubleData.Count + t.Uint64Data.Count;

    private static double[]? ReadReals(TensorProto tensor)
    {
        if (tensor.DataType is not (1 or 11) || tensor.Dims.Count > 1) return null;
        long length = tensor.Dims.Count == 0 ? 1 : tensor.Dims[0];
        if (length > TensorLayout.MaxRank) return null;
        var values = new double[(int)length];
        var bytes = tensor.RawData.Span;
        for (int i = 0; i < values.Length; i++)
            values[i] = tensor.DataType == 1
                ? bytes.IsEmpty ? tensor.FloatData[i] : BinaryPrimitives.ReadSingleLittleEndian(bytes[(i * 4)..])
                : bytes.IsEmpty ? tensor.DoubleData[i] : BinaryPrimitives.ReadDoubleLittleEndian(bytes[(i * 8)..]);
        return values;
    }

    // Only the small integer vectors needed to follow shape computations are decoded.
    private static long[]? ReadIntegers(TensorProto tensor)
    {
        if (tensor.DataType is not (6 or 7 or 9) || tensor.Dims.Count > 1) return null;
        var length = tensor.Dims.Count == 0 ? 1 : tensor.Dims[0];
        if (length > TensorLayout.MaxRank) return null;
        var values = new long[(int)length];
        var bytes = tensor.RawData.Span;
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = tensor.DataType switch
            {
                7 => bytes.IsEmpty ? tensor.Int64Data[i] : BinaryPrimitives.ReadInt64LittleEndian(bytes[(i * 8)..]),
                6 => bytes.IsEmpty ? tensor.Int32Data[i] : BinaryPrimitives.ReadInt32LittleEndian(bytes[(i * 4)..]),
                _ => bytes.IsEmpty ? tensor.Int32Data[i] : bytes[i]
            };
            if (tensor.DataType == 9 && values[i] is not (0 or 1)) return null;
        }
        return values;
    }
}
