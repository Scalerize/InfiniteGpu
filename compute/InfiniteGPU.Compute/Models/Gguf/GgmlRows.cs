using System.Globalization;
using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Keep each quantized row intact in the private stage archive. A U8 matrix stores
/// bytes per row; the SafeTensors string metadata records the GGML block encoding.</summary>
internal static class GgmlRows
{
    private const string Prefix = "infinitegpu.ggml.";

    internal static WeightSlice Logical(WeightSlice tensor)
    {
        if (tensor.Ggml is not { } type) return tensor;
        long width = Columns(tensor, type), height = tensor.Dimensions[0];
        return tensor with { Dimensions = [height, width], DType = "F32", Ggml = null, Length = checked(height * width * 4) };
    }

    internal static int Columns(WeightSlice tensor, GgmlType encoding)
    {
        if (tensor.DType != "U8" || tensor.Dimensions is not [> 0 and <= int.MaxValue, > 0 and <= int.MaxValue] ||
            tensor.Length != checked(tensor.Dimensions[0] * tensor.Dimensions[1]) || tensor.Offset < 0)
            throw GgufHeader.Invalid();
        var block = GgmlBlock.For(encoding);
        long stride = tensor.Dimensions[1];
        if (!GgmlBlock.IsQuantized(encoding) || stride % block.Bytes != 0) throw GgufHeader.Invalid();
        return checked((int)(stride / block.Bytes * block.Elements));
    }

    internal static void Write(Utf8JsonWriter json, IReadOnlyList<WeightSlice> weights)
    {
        bool open = false;
        foreach (var weight in weights)
        {
            if (weight.Ggml is not { } encoding) continue;
            Columns(weight, encoding);
            if (!open) json.WriteStartObject("__metadata__");
            open = true;
            json.WriteString(Prefix + weight.Name, ((uint)encoding).ToString(CultureInfo.InvariantCulture));
        }
        if (open) json.WriteEndObject();
    }

    internal static Dictionary<string, GgmlType>? Read(JsonElement root)
    {
        if (!root.TryGetProperty("__metadata__", out var fields) || fields.ValueKind != JsonValueKind.Object)
            return null;
        Dictionary<string, GgmlType>? types = null;
        foreach (var field in fields.EnumerateObject())
        {
            if (!field.Name.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            types ??= new(StringComparer.Ordinal);
            if (field.Value.ValueKind != JsonValueKind.String ||
                !uint.TryParse(field.Value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out uint value) ||
                !types.TryAdd(field.Name[Prefix.Length..], (GgmlType)value)) throw GgufHeader.Invalid();
        }
        return types;
    }
}
