using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed record OnnxExternalTensor(string Name, string? Location, int Type, long[] Dimensions,
    long? Offset, long? Length, long Bytes, long? Stride = null, long? Run = null)
{
    internal static bool HasData(TensorProto value) => value.RawData.Length != 0 || value.FloatData.Count != 0 ||
        value.Int32Data.Count != 0 || value.Int64Data.Count != 0 || value.DoubleData.Count != 0 ||
        value.StringData.Count != 0 || value.Uint64Data.Count != 0;

    internal static OnnxExternalTensor Read(TensorProto value, bool external, bool band = false)
    {
        if (value.Segment != null || HasData(value) ||
            external != (value.DataLocation == TensorProto.Types.DataLocation.External))
            throw new InvalidDataException("A tensor has conflicting or partial weight storage.");

        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in value.ExternalData)
            if (item.Key is not ("location" or "offset" or "length") &&
                (!band || item.Key is not ("igpu_stride" or "igpu_run")) || !properties.TryAdd(item.Key, item.Value))
                throw new NotSupportedException("Unsupported or duplicate external tensor property.");
        var location = properties.GetValueOrDefault("location");
        if (external && (string.IsNullOrEmpty(location) || location.IndexOfAny(['\\', ':', '\0', '?', '#', '%']) >= 0 ||
            location.Split('/').Any(s => s is "" or "." or "..")) || !external && value.Name.Length == 0)
            throw new InvalidDataException("Unresolvable ONNX weight reference.");

        long? Number(string key)
        {
            if (!properties.TryGetValue(key, out string? text)) return null;
            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long n)
                ? n : throw new InvalidDataException("Invalid offset or length in external tensor.");
        }
        var shape = value.Dims.ToArray();
        long bytes = new TensorLayout(value.DataType, shape).ByteCount;
        long? length = Number("length");
        if (length.HasValue && bytes != length)
            throw new InvalidDataException("The graph dimensions do not match the external weight length.");
        return new(value.Name, location, value.DataType, shape, Number("offset"), length, bytes,
            Number("igpu_stride"), Number("igpu_run"));
    }

    internal WeightRange Resolve(IReadOnlyDictionary<string, GraphWeightFile> assets,
        IReadOnlyDictionary<string, WeightSlice> checkpoint)
    {
        if (Location == null)
        {
            if (!checkpoint.TryGetValue(Name, out var item)) throw new InvalidDataException("Missing named SafeTensors weight.");
            return Bind(item);
        }
        if (!assets.TryGetValue(Location, out var asset))
            throw new InvalidDataException("The specified external weight is missing.");
        if (asset.Tensors is { } tensors) return Named(tensors);
        long start = Offset ?? 0;
        if (start > asset.Bytes || Bytes > asset.Bytes - start || (Length ?? asset.Bytes - start) != Bytes)
            throw new InvalidDataException("External weight lies outside its file.");
        return new(asset.LocalFile, start, Bytes);
    }

    internal long OffsetIn(GraphAsset asset)
    {
        if (asset.Tensors != null) return Named(asset.Tensors).Start;
        long start = Offset ?? 0;
        if (start > asset.Bytes || Bytes > asset.Bytes - start || (Length ?? asset.Bytes - start) != Bytes)
            throw new InvalidDataException("An external weight lies outside its file.");
        return start;
    }

    private WeightRange Named(IReadOnlyDictionary<string, WeightSlice> tensors)
    {
        // A composed pipeline can have several independent parameters called "weight".
        // Only the exact component folder can qualify a key from that file.
        const string prefix = "infinitegpu.component.";
        bool direct = tensors.TryGetValue(Name, out var item);
        if (Location != null && Name.StartsWith(prefix, StringComparison.Ordinal))
        {
            int slash = Location.IndexOf('/');
            int end = Name.IndexOf('.', prefix.Length);
            if (slash is >= 1 and <= 96 && end == prefix.Length + slash && end + 1 < Name.Length &&
                Name.AsSpan(prefix.Length, slash).SequenceEqual(Location.AsSpan(0, slash)) &&
                tensors.TryGetValue(Name[(end + 1)..], out var local))
            {
                if (direct) throw new InvalidDataException("Ambiguous component parameter.");
                return Bind(local);
            }
        }
        if (direct) return Bind(item!);
        throw new InvalidDataException("The checkpoint does not contain this initializer.");
    }

    private WeightRange Bind(WeightSlice tensor)
    {
        int type = tensor.DType switch
        {
            "F32" => 1, "U8" => 2, "I8" => 3, "U16" => 4, "I16" => 5, "I32" => 6, "I64" => 7,
            "BOOL" => 9, "F16" => 10, "F64" => 11, "U32" => 12, "U64" => 13, "BF16" => 16,
            "F8_E4M3" => 17, "F8_E5M2" => 19,
            _ => throw new NotSupportedException("Unsupported SafeTensors element encoding.")
        };
        if (Type != type || !Dimensions.AsSpan().SequenceEqual(tensor.Dimensions) || tensor.Length != Bytes ||
            Offset.HasValue && Offset != tensor.Offset)
            throw new InvalidDataException("SafeTensors storage disagrees with the graph shape, type or offset.");
        return new(tensor.File, tensor.Offset, Bytes);
    }
}

internal readonly record struct WeightRange(string File, long Start, long Length);
