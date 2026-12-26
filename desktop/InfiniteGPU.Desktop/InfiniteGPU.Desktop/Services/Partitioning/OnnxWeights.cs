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
internal sealed partial class OnnxWeights
{
    private readonly Dictionary<string, Stream>? _package;
    private readonly IReadOnlyDictionary<string, long>? _pinned;
    private readonly Dictionary<string, WeightSlice> _slices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WeightBand> _bands = new(StringComparer.Ordinal);
    private OnnxGraph? Original { get; init; }

    public OnnxWeights(IReadOnlyDictionary<string, Stream>? package, IReadOnlyDictionary<string, long>? pinned = null)
    {
        if (package != null) _package = new Dictionary<string, Stream>(package, StringComparer.Ordinal);
        _pinned = pinned;
    }

    public bool HasExternal => _slices.Count != 0 || Original != null;
    internal bool Pinned => _pinned != null;

    // A rewritten graph shares only the explicitly supplied streams. Its generated
    // tensor headers are private to the new plan and never alter the source graph.
    internal static OnnxWeights ForRewrite(OnnxGraph source) => new(null) { Original = source };

    // Fields 1 through 15 in GraphProto, TensorProto.raw_data and ModelProto.graph all have one-byte tags.
    public static long WireBytes(long length) =>
        length > int.MaxValue ? checked(length + 6) : 1L + CodedOutputStream.ComputeLengthSize((int)length) + length;

    public (TensorLayout Layout, long WireBytes, long RemoteRuns) Inspect(TensorProto tensor)
    {
        if (Original != null && Original.TryResolve(tensor.Name, out var existing) &&
            ReferenceEquals(tensor, existing.Dense)) return (existing.Layout, existing.SerializedBytes, existing.RemoteRuns);
        if (_bands.TryGetValue(tensor.Name, out var band))
        {
            if (!ReferenceEquals(tensor, band.Header)) throw new InvalidDataException("Duplicate initializer name.");
            var data = new TensorLayout(tensor.DataType, tensor.Dims.ToArray());
            long runs = band.External is { Stream: null } ? data.ByteCount / band.Run : 0;
            return (data, WireBytes(tensor.CalculateSize() + WireBytes(data.ByteCount)), runs);
        }
        if (tensor.DataLocation != TensorProto.Types.DataLocation.External && tensor.ExternalData.Count == 0)
            return (Inline(tensor), WireBytes(tensor.CalculateSize()), 0);

        if (_package is null && _pinned is null)
            throw new NotSupportedException("External weights require caller-supplied streams for this model package.");
        if (tensor.DataLocation != TensorProto.Types.DataLocation.External || tensor.Segment != null ||
            tensor.RawData.Length != 0 || TypedCount(tensor) != 0)
            throw new InvalidDataException("A tensor has conflicting or partial weight storage.");

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in tensor.ExternalData)
            if (pair.Key is not ("location" or "offset" or "length") || !metadata.TryAdd(pair.Key, pair.Value))
                throw new NotSupportedException("Unsupported or duplicate external tensor metadata.");

        if (!metadata.TryGetValue("location", out var key) || string.IsNullOrEmpty(key)
            || key.IndexOfAny(['\\', ':', '\0']) >= 0 || key.Split('/').Any(s => s is "" or "." or ".."))
            throw new InvalidDataException("A required weight location is invalid.");
        long size;
        Stream? stream = null;
        if (_package != null && _package.TryGetValue(key, out stream) && stream is { CanRead: true, CanSeek: true })
            size = stream.Length;
        else if (_pinned == null || !_pinned.TryGetValue(key, out size))
            throw new InvalidDataException("A required weight stream is absent or not seekable.");

        var layout = new TensorLayout(tensor.DataType, tensor.Dims.ToArray());
        var bytes = layout.ByteCount;
        var offset = Number(metadata, "offset", 0);
        var length = Number(metadata, "length", size - offset);
        // An external matrix may be larger than any managed array. Only a selected
        // stage is required to fit the wire and memory limits.
        if (offset > size || length != bytes || length > size - offset)
            throw new InvalidDataException("Invalid external weight slice.");

        var header = tensor.Clone();
        header.ExternalData.Clear();
        header.DataLocation = TensorProto.Types.DataLocation.Default;
        var slice = new WeightSlice(stream, key, offset, length, header);
        _slices.Add(tensor.Name, slice);
        if (layout.Dimensions.Length <= 1 && layout.ElementType is 1 or 6 or 7 or 11 && length <= TensorLayout.MaxRank * 8)
            layout = Inline(slice.Load(default));
        return (layout, WireBytes(header.CalculateSize() + (length == 0 ? 0 : WireBytes(length))), stream == null ? 1 : 0);
    }

    public TensorProto Materialize(TensorProto source, CancellationToken token) =>
        _bands.TryGetValue(source.Name, out var band) ? band.Load(token) :
        Original != null ? Original.Weights.Materialize(source, token) :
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

    private sealed record WeightSlice(Stream? Stream, string Key, long Offset, long Length, TensorProto Header)
    {
        internal TensorProto Reference(TensorProto value, long start, long stride, long run, long length)
        {
            value.DataLocation = TensorProto.Types.DataLocation.External;
            value.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = Key });
            Add("offset", checked(Offset + start));
            Add("length", length);
            if (length != run)
            {
                Add("igpu_stride", stride);
                Add("igpu_run", run);
            }
            return value;

            void Add(string name, long n) => value.ExternalData.Add(new StringStringEntryProto
                { Key = name, Value = n.ToString(CultureInfo.InvariantCulture) });
        }

        public TensorProto Load(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Length > Array.MaxLength) throw new InvalidDataException("An ONNX stage exceeds the array limit.");
            if (Stream == null) return Reference(Header.Clone(), 0, Length, Length, Length);
            var bytes = GC.AllocateUninitializedArray<byte>((int)Length);
            Read(bytes, 0, Length, bytes.Length, token);
            var value = Header.Clone();
            // The fresh array is now owned exclusively by ByteString.
            value.RawData = UnsafeByteOperations.UnsafeWrap(bytes);
            return value;
        }

        public void Read(Span<byte> target, long relative, long stride, int run, CancellationToken token)
        {
            if (Stream == null) throw new InvalidOperationException("This weight belongs to the stage worker.");
            long previous = Stream.Position;
            try
            {
                while (!target.IsEmpty)
                {
                    if (relative < 0 || relative > Length - run) throw new InvalidDataException("Invalid ONNX band.");
                    Stream.Position = checked(Offset + relative);
                    int read = 0;
                    while (read < run)
                    {
                        token.ThrowIfCancellationRequested();
                        int step = Stream.Read(target.Slice(read, Math.Min(run - read, 1 << 20)));
                        if (step <= 0) throw new EndOfStreamException("Truncated external tensor.");
                        read += step;
                    }
                    target = target[run..];
                    if (!target.IsEmpty) relative = checked(relative + stride);
                }
            }
            finally
            {
                Stream.Position = previous;
            }
        }
    }
}
