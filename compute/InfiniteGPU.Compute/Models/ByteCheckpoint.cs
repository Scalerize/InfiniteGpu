using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Bind only declared byte encodings. Identical E4M3 payloads can use very
/// different scale grids, with or without quantization of the linear input.</summary>
internal sealed partial class ByteCheckpoint
{
    private readonly JsonElement _settings;
    private readonly JsonElement _description;
    private readonly IReadOnlyDictionary<string, WeightSlice> _source;

    private ByteCheckpoint(JsonElement description, IReadOnlyDictionary<string, WeightSlice> source)
    {
        _description = description;
        _settings = description.GetProperty("quantization_config");
        _source = source;
        if (!Empty(_settings, "kv_cache_scheme") || !Empty(_settings, "kv_cache_quant_method"))
            throw new NotSupportedException("The checkpoint requires a quantized key/value cache.");
    }

    internal static bool IsWeight(WeightSlice t) => t.DType is "I8" or "F8_E4M3" &&
        t.Name.EndsWith(".weight", StringComparison.Ordinal);

    internal static bool ExtraCalibration(string key) =>
        key.EndsWith(".input_scale", StringComparison.Ordinal) || key.EndsWith(".activation_scale", StringComparison.Ordinal) ||
        key.EndsWith(".weight_scale", StringComparison.Ordinal) || key.EndsWith(".weight_scale_inv", StringComparison.Ordinal);

    internal static bool Described(JsonElement description) =>
        description.TryGetProperty("quantization_config", out var config) && config.ValueKind == JsonValueKind.Object &&
        config.TryGetProperty("quant_method", out var method) && method.ValueKind == JsonValueKind.String &&
        (method.GetString() is "compressed-tensors" or "fp8" ||
            method.GetString() == "modelopt" && Text(config, "quant_algo") == "FP8");

    internal static ByteCheckpoint? Open(JsonElement description, IReadOnlyDictionary<string, WeightSlice> source)
    {
        if (!Described(description) || !source.Values.Any(IsWeight)) return null;
        return new(description, source);
    }

    internal (TensorShape Logical, GroupedPacking Format) Bind(WeightSlice item)
    {
        if (!IsWeight(item) || item.Dimensions.Length is not (2 or 3) ||
            item.Dimensions.Any(n => n <= 0 || n > int.MaxValue))
            throw new InvalidDataException(TensorProgram.Incomplete);
        string name = GroupedPacking.Prefix(item.Name);
        foreach (var suffix in new[] { "weight_zero_point", "input_zero_point", "weight_g_idx", "weight_global_scale", "input_global_scale" })
            if (_source.ContainsKey(name + suffix)) throw new NotSupportedException("Unexpected byte calibration parameter.");
        var format = Text(_settings, "quant_method") switch
        {
            "fp8" => Fine(item, name),
            "modelopt" => ModelOpt(item, name),
            "compressed-tensors" => Compressed(item, name),
            _ => throw new NotSupportedException(TensorProgram.Incomplete)
        };
        if (item.DType != (format.Order == PackingOrder.Int8 ? "I8" : "F8_E4M3"))
            throw new InvalidDataException("Quantization metadata does not match the stored weights.");
        return (new TensorShape(item.Name, item.Dimensions) { StorageType = format.LogicalType }, format);
    }

    private GroupedPacking Fine(WeightSlice item, string prefix)
    {
        if (Text(_settings, "fmt") is not (null or "e4m3") ||
            Text(_settings, "scale_fmt") is not (null or "float" or "fp32") ||
            Matches(_settings, "ignored_layers", Module(item, prefix)))
            throw new NotSupportedException("Unsupported FP8 format or quantized ignored layer.");
        bool blocks = !Empty(_settings, "weight_block_size");
        bool inverse = _source.ContainsKey(prefix + "weight_scale_inv");
        if (blocks && !inverse) throw new InvalidDataException("Block FP8 requires an inverse weight scale grid.");
        var scale = Get(prefix + (inverse ? "weight_scale_inv" : "weight_scale"));
        var (rows, group) = blocks ? Size(_settings, "weight_block_size") : (0, (int)item.Dimensions[^1]);
        var layout = blocks ? ScaleLayout.Grid : ScalarLayout(scale);
        var input = Text(_settings, "activation_scheme") switch
        {
            "dynamic" => new ActivationLayout(ActivationPrecision.E4M3, blocks ? group : 0),
            "static" => Static(prefix + (inverse ? "activation_scale" : "input_scale"), ActivationPrecision.E4M3),
            _ => throw new NotSupportedException("Missing or unsupported FP8 activation scheme.")
        };
        return new(8, group, scale.DType, inverse ? PackingOrder.FineGrainedFp8 : PackingOrder.Fp8)
            { Scales = new(rows, layout, input) };
    }

    // A component-local declaration names its modules relative to the declared root.
    // Keep absolute tensor names for the storage and the scale lookups.
    private string Module(WeightSlice item, string prefix)
    {
        var module = item.PackingModule ?? prefix[..^1];
        int dot = module.IndexOf('.');
        return dot > 0 && _description.TryGetProperty(module.AsSpan(0, dot), out var role) &&
            role.ValueKind == JsonValueKind.Array && role.GetArrayLength() == 2 &&
            role[0].ValueKind == JsonValueKind.String && role[0].GetString() == "diffusers"
            ? module[(dot + 1)..] : module;
    }

    private ActivationLayout Static(string key, ActivationPrecision precision)
    {
        var input = Get(key);
        return new(precision, ScaleType: input.DType, Vector: ScalarLayout(input) == ScaleLayout.Vector);
    }

    private WeightSlice Get(string key) =>
        _source.TryGetValue(key, out var item) && ByteScales.IsReal(item.DType)
            ? item : throw new InvalidDataException($"Missing or incompatible scale {key}.");

    private static ScaleLayout ScalarLayout(WeightSlice scale) => scale.Dimensions switch
    {
        [] => ScaleLayout.Scalar,
        [1] => ScaleLayout.Vector,
        _ => throw new InvalidDataException("Expected a single calibration scale.")
    };

    private static bool Empty(JsonElement obj, string key) =>
        !obj.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null;

    private static string? Text(JsonElement obj, string key) =>
        !obj.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null ? null :
            value.ValueKind == JsonValueKind.String ? value.GetString() : throw new InvalidDataException(TensorProgram.Incomplete);

    private static int Positive(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) && n > 0
            ? n : throw new InvalidDataException("Invalid quantization group size.");

    private static (int Rows, int Columns) Size(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var block) && block.ValueKind == JsonValueKind.Array && block.GetArrayLength() == 2
            ? (Positive(block[0]), Positive(block[1])) : throw new InvalidDataException("Invalid quantization block.");
}
