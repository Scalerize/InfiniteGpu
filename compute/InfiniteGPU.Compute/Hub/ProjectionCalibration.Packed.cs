using System.Text.Json;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

internal static partial class ProjectionCalibration
{
    internal static ProjectionEncoding Packed(IReadOnlyDictionary<string, WeightSlice> source, string? declared,
        Predicate<string> supported)
    {
        var headers = declared == null ? null : TensorCoreLayers(declared);
        var used = new HashSet<string>(StringComparer.Ordinal);
        ProjectionEncoding result = ProjectionEncoding.Dense;
        foreach (var weight in source.Values)
        {
            if (weight.DType is "F16" or "BF16" or "F32" || !weight.Name.EndsWith(".weight", StringComparison.Ordinal))
                continue;
            string name = weight.Name[..^".weight".Length];
            if (!supported(name) || weight.Dimensions is not [> 0 and <= int.MaxValue, > 0 and <= 65536])
                throw new NotSupportedException("The selected projection does not support this encoding.");
            var encoding = weight.DType switch
            {
                "I8" when source.ContainsKey(name + ".weight_s_rel") => ProjectionEncoding.SixBit,
                "I8" => ProjectionEncoding.Int8,
                "U8" => ProjectionEncoding.TensorCore,
                "I32" => ProjectionEncoding.Fitq,
                _ => throw new NotSupportedException("An additional projection format is required.")
            };
            if (result != ProjectionEncoding.Dense && result != encoding)
                throw new NotSupportedException("Multiple calibration conventions in one component are not supported.");
            result = encoding;
            used.Add(weight.Name);
            bool described = headers?.Remove(name) == true;
            if (described && encoding != ProjectionEncoding.TensorCore)
                throw new InvalidDataException("A projection disagrees with the declared format.");
            if (source.TryGetValue(name + ".comfy_quant", out var marker))
            {
                ProjectionMarker.Validate(marker);
                used.Add(marker.Name);
            }
            else if (!described) throw new InvalidDataException("The packed projection lacks a calibration marker.");
            if (encoding == ProjectionEncoding.Fitq)
            {
                var layout = FitqProjection.Bind(weight, k => source.GetValueOrDefault(k));
                used.Add(layout.Scales.Name);
                used.Add(layout.Signs.Name);
            }
            else if (encoding == ProjectionEncoding.Int8)
            {
                var scale = source.GetValueOrDefault(name + ".weight_scale");
                if (scale is not { DType: "F32", Dimensions: [var rows, 1] } || rows != weight.Dimensions[0])
                    throw new InvalidDataException("Expected one FP32 scale per output channel.");
                used.Add(scale.Name);
            }
            else
            {
                var projection = CalibratedProjection.Bind(weight, key =>
                    source.GetValueOrDefault(key.Replace(".cublas_scale", ".weight_scale", StringComparison.Ordinal)
                        .Replace(".cublas_global", ".weight_scale_2", StringComparison.Ordinal)));
                used.Add(projection.Scales.Name);
                used.Add(projection.Gain.Name);
            }
        }
        if (headers?.Count > 0 || source.Values.Any(w => !used.Contains(w.Name) &&
            (w.DType is not ("F32" or "F16" or "BF16") || ByteCheckpoint.ExtraCalibration(w.Name) ||
                CalibratedProjection.IsSide(w.Name) || w.Name.EndsWith(".weight_scale_2", StringComparison.Ordinal) ||
                w.Name.EndsWith(".weight_correction", StringComparison.Ordinal) ||
                w.Name.EndsWith(".weight_codebook", StringComparison.Ordinal))))
            throw new NotSupportedException("An unpaired or unknown calibration parameter is present.");
        return result;
    }

    private static HashSet<string> TensorCoreLayers(string raw)
    {
        using var description = JsonDocument.Parse(raw, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = description.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("layers", out var layers) ||
            layers.ValueKind != JsonValueKind.Object ||
            root.TryGetProperty("format_version", out var version) &&
                (version.ValueKind != JsonValueKind.String || version.GetString() != "1.0"))
            throw new InvalidDataException("Invalid quantization metadata.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var layer in layers.EnumerateObject())
        {
            if (layer.Value.ValueKind != JsonValueKind.Object || !layer.Value.TryGetProperty("format", out var format) ||
                format.ValueKind != JsonValueKind.String || format.GetString() != "nvfp4" ||
                layer.Value.EnumerateObject().Any(p => p.Name != "format") || !names.Add(layer.Name))
                throw new NotSupportedException("Unknown tensor core packing.");
        }
        if (names.Count == 0) throw new InvalidDataException("Empty quantization metadata.");
        return names;
    }
}
