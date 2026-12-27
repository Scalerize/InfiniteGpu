using System.Text.Json;
using System.Text.RegularExpressions;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>A per-layer weight-only declaration in the SafeTensors directory.
/// Validate all source names before renaming, then use the regular byte projection
/// reader with scalar weight scales and no activation conversion.</summary>
internal static partial class ProjectionCalibration
{
    [GeneratedRegex(@"\Amodel\.diffusion_model\.transformer_blocks\.\d+\.(?:(?:audio_)?ff\.net\.(?:0\.proj|2)|(?:(?:audio_)?attn[12]|audio_to_video_attn|video_to_audio_attn)\.to_(?:q|k|v|out\.0))\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Supported();

    internal static void Validate(string raw, IReadOnlyDictionary<string, WeightSlice> source)
    {
        using var description = JsonDocument.Parse(raw, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = description.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format_version", out var version) ||
            version.ValueKind != JsonValueKind.String || version.GetString() != "1.0" ||
            !root.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Object ||
            root.EnumerateObject().Any(x => x.Name is not ("format_version" or "layers")))
            throw new InvalidDataException("Unknown per-layer quantization declaration.");
        int seen = 0;
        foreach (var layer in layers.EnumerateObject())
        {
            string key = layer.Name;
            if (layer.Value.ValueKind != JsonValueKind.Object || !layer.Value.TryGetProperty("format", out var format) ||
                format.ValueKind != JsonValueKind.String || format.GetString() != "float8_e4m3fn" ||
                layer.Value.EnumerateObject().Any(p => p.Name != "format") || !Supported().IsMatch(key) ||
                source.GetValueOrDefault(key + ".weight") is not { DType: "F8_E4M3", Dimensions: [> 0, > 0] } ||
                source.GetValueOrDefault(key + ".weight_scale") is not { DType: "F32", Dimensions: [] or [1] } ||
                source.GetValueOrDefault(key + ".comfy_quant") is not { DType: "U8", Dimensions: [27] })
                throw new NotSupportedException("Unsupported or incomplete FP8 projection metadata.");
            seen++;
        }
        if (seen == 0 || seen != source.Values.Count(ByteCheckpoint.IsWeight) ||
            seen != source.Keys.Count(k => k.EndsWith(".comfy_quant", StringComparison.Ordinal)) ||
            seen != source.Keys.Count(ByteCheckpoint.ExtraCalibration))
            throw new InvalidDataException("Unmatched FP8 tensors in the selected component.");
    }

    internal static PipelineFile Describe<T>(string name, T component, bool calibrated) where T : class =>
        Describe(name, component, calibrated ? ProjectionEncoding.Float8 : ProjectionEncoding.Dense);

    internal static PipelineFile Describe<T>(string name, T component, ProjectionEncoding encoding) where T : class
    {
        if (encoding is not (ProjectionEncoding.Float8 or ProjectionEncoding.Int8))
            return ComponentCheckpoint.Describe(name, component);
        bool integer = encoding == ProjectionEncoding.Int8;
        var obj = JsonSerializer.SerializeToNode(component, ComponentCheckpoint.Encoding)!.AsObject();
        obj["quantization_config"] = JsonSerializer.SerializeToNode(new
        {
            quant_method = "compressed-tensors",
            format = integer ? "int-quantized" : "float-quantized",
            config_groups = new
            {
                weights = new
                {
                    targets = new[] { "Linear" },
                    weights = new
                    {
                        type = integer ? "int" : "float", strategy = integer ? "channel" : "tensor",
                        symmetric = true, dynamic = false, num_bits = 8
                    }
                }
            }
        });
        return ComponentCheckpoint.Describe(name, obj);
    }
}
