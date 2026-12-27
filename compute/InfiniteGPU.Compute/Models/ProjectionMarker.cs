using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

internal static class ProjectionMarker
{
    internal static void Validate(WeightSlice marker)
    {
        if (marker is not { DType: "U8", Dimensions: [>= 2 and <= 512] } || marker.Dimensions[0] != marker.Length)
            throw new InvalidDataException("A calibration marker must be a short byte vector.");
    }

    internal static JsonElement Read(WeightSlice marker, string expected)
    {
        Validate(marker);
        Span<byte> bytes = stackalloc byte[(int)marker.Length];
        using (var file = File.OpenHandle(marker.File, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess))
            TensorFile.ReadExactly(file, bytes, marker.Offset);
        JsonElement config;
        try { config = JsonElement.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 3 }); }
        catch (JsonException ex) { throw new InvalidDataException("Malformed projection marker.", ex); }
        if (config.ValueKind != JsonValueKind.Object || !config.TryGetProperty("format", out var format) ||
            format.ValueKind != JsonValueKind.String || format.GetString() != expected)
            throw new InvalidDataException("The selected projection does not match its format marker.");
        return config;
    }

    internal static int Rotation(WeightSlice marker, string expected, int columns, int group = 0)
    {
        var config = ProjectionMarker.Read(marker, expected);
        bool rotate = expected == "w6a8_int8";
        int rotation = 256;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Read(config, false);
        if (expected == "w6a8_int8" && group != 16 && !seen.Contains("group_size"))
            throw new InvalidDataException("Missing non-default quantization group size.");
        if (!rotate) return 0;
        if (rotation < 4 || rotation > columns || columns % rotation != 0 ||
            !System.Numerics.BitOperations.IsPow2(rotation) ||
            System.Numerics.BitOperations.Log2((uint)rotation) % 2 != 0)
            throw new NotSupportedException("Invalid orthogonal projection group size.");
        return rotation;

        void Read(JsonElement obj, bool nested)
        {
            foreach (var field in obj.EnumerateObject())
            {
                if (!seen.Add(field.Name)) throw new InvalidDataException("Ambiguous projection marker.");
                var value = field.Value;
                switch (field.Name)
                {
                    case "format" when !nested: break;
                    case "params" when !nested && value.ValueKind == JsonValueKind.Object: Read(value, true); break;
                    case "group_size" when group > 0 && value.ValueKind == JsonValueKind.Number &&
                        value.TryGetInt32(out int size) && group == size: break;
                    case "convrot" when expected == "int8_tensorwise" &&
                        value.ValueKind is JsonValueKind.True or JsonValueKind.False: rotate = value.GetBoolean(); break;
                    case "convrot_groupsize" when expected != "nvfp4" && value.ValueKind == JsonValueKind.Number &&
                        value.TryGetInt32(out rotation): break;
                    default: throw new NotSupportedException("Unknown projection option.");
                }
            }
        }
    }
}
