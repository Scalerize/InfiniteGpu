using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Google.Protobuf;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>External weights are resolved exclusively from a caller-owned package. No path is ever opened.</summary>
internal sealed class OnnxWeights
{
    private readonly Dictionary<string, Stream>? _package;
    private readonly Dictionary<string, WeightSlice> _slices = new(StringComparer.Ordinal);

    public OnnxWeights(IReadOnlyDictionary<string, Stream>? package)
    {
        if (package != null) _package = new Dictionary<string, Stream>(package, StringComparer.Ordinal);
    }

    public bool HasExternal => _slices.Count != 0;

    // Fields 1 through 15 in GraphProto, TensorProto.raw_data and ModelProto.graph all have one-byte tags.
    public static long WireBytes(long length) =>
        length > int.MaxValue ? checked(length + 6) : 1L + CodedOutputStream.ComputeLengthSize((int)length) + length;

    public (TensorLayout Layout, long WireBytes) Inspect(TensorProto tensor)
    {
        if (tensor.DataLocation != TensorProto.Types.DataLocation.External && tensor.ExternalData.Count == 0)
            return (Inline(tensor), WireBytes(tensor.CalculateSize()));

        if (_package is null)
            throw new NotSupportedException("External weights require caller-supplied streams for this model package.");
        if (tensor.DataLocation != TensorProto.Types.DataLocation.External || tensor.Segment != null ||
            tensor.RawData.Length != 0 || TypedCount(tensor) != 0)
            throw new InvalidDataException("A tensor has conflicting or partial weight storage.");

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in tensor.ExternalData)
            if (pair.Key is not ("location" or "offset" or "length") || !metadata.TryAdd(pair.Key, pair.Value))
                throw new NotSupportedException("Unsupported or duplicate external tensor metadata.");

        if (!metadata.TryGetValue("location", out var key) || string.IsNullOrEmpty(key)
            || key.IndexOfAny(['\\', ':', '\0']) >= 0 || key.Split('/').Any(s => s is "" or "." or "..")
            || !_package.TryGetValue(key, out var stream) || stream is not { CanRead: true, CanSeek: true })
            throw new InvalidDataException("A required weight stream is absent or not seekable.");

        var layout = new TensorLayout(tensor.DataType, tensor.Dims.ToArray());
        var bytes = layout.ByteCount;
        var offset = Number(metadata, "offset", 0);
        var length = Number(metadata, "length", stream.Length - offset);
        if (offset > stream.Length || length != bytes || length > stream.Length - offset || length > Array.MaxLength)
            throw new InvalidDataException("A weight slice is invalid or too large to embed in an ONNX stage.");

        var header = tensor.Clone();
        header.ExternalData.Clear();
        header.DataLocation = TensorProto.Types.DataLocation.Default;
        var slice = new WeightSlice(stream, offset, (int)length, header);
        _slices.Add(tensor.Name, slice);
        if (layout.ElementType is 1 or 6 or 7 or 11 && length <= TensorLayout.MaxRank * 8)
            layout = Inline(slice.Load(default));
        return (layout, WireBytes(header.CalculateSize() + (length == 0 ? 0 : WireBytes(length))));
    }

    public TensorProto Materialize(TensorProto source, CancellationToken token) =>
        _slices.TryGetValue(source.Name, out var slice) ? slice.Load(token) : source;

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
                21 or 22 or 23 => byteLength,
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
        }
        return new(tensor.DataType, shape, ReadIntegers(tensor), ReadReals(tensor));
    }

    private static long TypedCount(TensorProto t) => (long)t.FloatData.Count + t.Int32Data.Count +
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

    private static long Number(Dictionary<string, string> metadata, string key, long fallback)
    {
        if (!metadata.TryGetValue(key, out var text)) return fallback;
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long number)
            ? number : throw new InvalidDataException("Invalid offset or length in external tensor.");
    }

    // Only the small integer vectors needed to follow shape computations are decoded.
    private static long[]? ReadIntegers(TensorProto tensor)
    {
        if (tensor.DataType is not (6 or 7) || tensor.Dims.Count > 1) return null;
        var length = tensor.Dims.Count == 0 ? 1 : tensor.Dims[0];
        if (length > TensorLayout.MaxRank) return null;
        var values = new long[(int)length];
        var bytes = tensor.RawData.Span;
        for (int i = 0; i < values.Length; i++)
            values[i] = tensor.DataType == 7
                ? bytes.IsEmpty ? tensor.Int64Data[i] : BinaryPrimitives.ReadInt64LittleEndian(bytes[(i * 8)..])
                : bytes.IsEmpty ? tensor.Int32Data[i] : BinaryPrimitives.ReadInt32LittleEndian(bytes[(i * 4)..]);
        return values;
    }

    private sealed record WeightSlice(Stream Stream, long Offset, int Length, TensorProto Header)
    {
        public TensorProto Load(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            long previous = Stream.Position;
            var bytes = GC.AllocateUninitializedArray<byte>(Length);
            try
            {
                Stream.Position = Offset;
                int read = 0;
                while (read < bytes.Length)
                {
                    token.ThrowIfCancellationRequested();
                    int step = Stream.Read(bytes.AsSpan(read, Math.Min(bytes.Length - read, 1 << 20)));
                    if (step <= 0) throw new EndOfStreamException("Truncated external tensor.");
                    read += step;
                }
            }
            finally
            {
                Stream.Position = previous;
            }
            var value = Header.Clone();
            // The fresh array is now owned exclusively by ByteString.
            value.RawData = UnsafeByteOperations.UnsafeWrap(bytes);
            return value;
        }
    }
}
