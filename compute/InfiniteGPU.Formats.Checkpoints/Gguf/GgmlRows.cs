using System.Globalization;
using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Keep each quantized row intact in the private stage archive. A U8 matrix stores
/// bytes per row; the SafeTensors string metadata records the GGML block encoding.</summary>
internal static class GgmlRows
{
    private const string Prefix = "infinitegpu.ggml.";
    internal const string ShapeKey = "comfy.gguf.orig_shape.";

    // Exporters sometimes flatten a dense matrix or convolution to prevent
    // quantization. Restore only an explicit shape with exactly the same bytes.
    internal static WeightSlice[] Component(GgufHeader header, string volume) =>
        Map(header, (item, shape) => Physical(item with { Volume = volume }, item.Name, shape));

    internal static T[] Map<T>(GgufHeader header, Func<GgufTensor, long[], T> convert)
    {
        int shapes = header.Fields.Keys.Count(k => k.StartsWith(ShapeKey, StringComparison.Ordinal));
        var result = new T[header.Tensors.Count];
        for (int i = 0; i < result.Length; ++i)
        {
            var item = header.Tensors[i];
            long[] dimensions = item.Dimensions;
            if (header.Values<int>(ShapeKey + item.Name) is { } original)
            {
                if (original.Any(n => n <= 0) || GgmlBlock.IsQuantized(item.Type))
                    throw GgufHeader.Invalid();
                var shape = Array.ConvertAll(original, d => (long)d);
                long count = shape.Aggregate(1L, (n, d) => checked(n * d));
                if (!dimensions.AsSpan().SequenceEqual(shape) && (dimensions.Length != 1 || dimensions[0] != count))
                    throw GgufHeader.Invalid();
                dimensions = shape;
                --shapes;
            }
            result[i] = convert(item, dimensions);
        }
        if (shapes != 0) throw GgufHeader.Invalid();
        return result;
    }

    internal static WeightSlice Physical(GgufTensor item, string name, long[] dimensions)
    {
        string dtype = item.Type switch
        {
            GgmlType.F32 => "F32", GgmlType.F16 => "F16", GgmlType.Bf16 => "BF16",
            _ when dimensions.Length == 2 && GgmlBlock.IsQuantized(item.Type) => "U8",
            _ => throw new NotSupportedException(CheckpointMessages.Incomplete)
        };
        var slice = new WeightSlice(name, item.Volume ?? throw GgufHeader.Invalid(),
            item.Offset, item.Length, dtype, dimensions);
        if (dtype != "U8") return slice;
        long stride = GgmlBlock.For(item.Type).RowBytes(dimensions[1]);
        return slice with { Dimensions = [dimensions[0], stride], Ggml = item.Type };
    }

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
