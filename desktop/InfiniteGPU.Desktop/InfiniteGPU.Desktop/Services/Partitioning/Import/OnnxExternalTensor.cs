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
    long? Offset, long? Length, int Bytes)
{
    internal static bool HasData(TensorProto value) => value.RawData.Length != 0 || value.FloatData.Count != 0 ||
        value.Int32Data.Count != 0 || value.Int64Data.Count != 0 || value.DoubleData.Count != 0 ||
        value.StringData.Count != 0 || value.Uint64Data.Count != 0;

    internal static OnnxExternalTensor Read(TensorProto value, bool external)
    {
        if (value.Segment != null || HasData(value) ||
            external != (value.DataLocation == TensorProto.Types.DataLocation.External))
            throw new InvalidDataException("A tensor has conflicting or partial weight storage.");

        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in value.ExternalData)
            if (item.Key is not ("location" or "offset" or "length") || !properties.TryAdd(item.Key, item.Value))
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
        if (bytes > Array.MaxLength || length.HasValue && bytes != length)
            throw new InvalidDataException("The graph dimensions do not match the external weight length.");
        return new(value.Name, location, value.DataType, shape, Number("offset"), length, (int)bytes);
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
        if (asset.Tensors is { } tensors)
        {
            if (!tensors.TryGetValue(Name, out var named))
                throw new InvalidDataException("The SafeTensors archive does not contain this graph initializer.");
            return Bind(named);
        }
        long start = Offset ?? 0;
        if (start > asset.Bytes || Bytes > asset.Bytes - start || (Length ?? asset.Bytes - start) != Bytes)
            throw new InvalidDataException("External weight lies outside its file.");
        return new(asset.LocalFile, start, Bytes);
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

internal readonly record struct WeightRange(string File, long Start, int Length);
