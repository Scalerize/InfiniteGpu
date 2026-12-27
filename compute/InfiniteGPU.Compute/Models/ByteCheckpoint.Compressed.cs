using System.Text.Json;
using System.Text.RegularExpressions;

namespace InfiniteGPU.Compute.Models;

internal sealed partial class ByteCheckpoint
{
    private JsonElement CompressionGroup(string module, bool modelOpt)
    {
        if (Matches(_settings, "ignore", module, wildcard: modelOpt) ||
            Text(_settings, "quantization_status") is not (null or "compressed") ||
            !_settings.TryGetProperty("config_groups", out var groups) || groups.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The quantized projection is missing its compression group.");
        JsonElement? selected = null;
        foreach (var entry in groups.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object) throw new InvalidDataException(TensorProgram.Incomplete);
            if (!Matches(entry.Value, "targets", module, linear: true)) continue;
            if (selected.HasValue) throw new NotSupportedException("Ambiguous compression group.");
            selected = entry.Value;
        }
        if (selected is not { } config || !config.TryGetProperty("weights", out var weights) ||
            weights.ValueKind != JsonValueKind.Object || !Empty(config, "output_activations") ||
            !weights.TryGetProperty("dynamic", out var dynamic) || dynamic.ValueKind != JsonValueKind.False)
            throw new NotSupportedException("Expected frozen byte weights without output quantization.");
        return config;
    }

    private GroupedPacking Compressed(WeightSlice item, string prefix)
    {
        var config = CompressionGroup(Module(item, prefix), false);
        var weights = config.GetProperty("weights");
        var kind = Precision(weights);
        bool integer = kind == ActivationPrecision.Int8;
        var format = Text(config, "format") ?? Text(_settings, "format");
        if (format != "naive-quantized" && format != (integer ? "int-quantized" : "float-quantized"))
            throw new NotSupportedException("Unsupported compressed-tensors packing.");
        var scale = Get(prefix + "weight_scale");
        int width = (int)item.Dimensions[^1];
        var (rows, columns, layout) = Text(weights, "strategy") switch
        {
            "tensor" => (0, width, ScalarLayout(scale)),
            "channel" => (1, width, ScaleLayout.Grid),
            "group" => (1, Group(weights), ScaleLayout.Grid),
            "block" => Grid(Size(weights, "block_structure")),
            _ => throw new NotSupportedException("Unsupported weight scale strategy.")
        };
        var input = Empty(config, "input_activations") ? null : Input(config.GetProperty("input_activations"), prefix);
        return new(8, columns, scale.DType, integer ? PackingOrder.Int8 : PackingOrder.Fp8)
            { Scales = new(rows, layout, input) };

        static (int, int, ScaleLayout) Grid((int Rows, int Columns) block) => (block.Rows, block.Columns, ScaleLayout.Grid);
    }

    private ActivationLayout Input(JsonElement args, string prefix)
    {
        var precision = Precision(args);
        if (!args.TryGetProperty("dynamic", out var mode)) throw new InvalidDataException(TensorProgram.Incomplete);
        return (mode.ValueKind, Text(args, "strategy")) switch
        {
            (JsonValueKind.True, "token") => new(precision),
            (JsonValueKind.True, "group") => new(precision, Group(args)),
            (JsonValueKind.False, "tensor") => Static(prefix + "input_scale", precision),
            _ => throw new NotSupportedException("Unsupported input quantization.")
        };
    }

    private static int Group(JsonElement args) => args.TryGetProperty("group_size", out var group)
        ? Positive(group) : throw new InvalidDataException("Missing quantization group size.");

    private static ActivationPrecision Precision(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("num_bits", out var bits) || Positive(bits) != 8 ||
            !args.TryGetProperty("symmetric", out var symmetric) || symmetric.ValueKind != JsonValueKind.True ||
            !Empty(args, "scale_dtype") || Text(args, "actorder") is not (null or "weight" or "static"))
            throw new NotSupportedException("Expected symmetric byte quantization with floating point scales.");
        return Text(args, "type") switch
        {
            "int" => ActivationPrecision.Int8,
            "float" => ActivationPrecision.E4M3,
            _ => throw new NotSupportedException("Unsupported 8-bit numeric format.")
        };
    }

    private static bool Matches(JsonElement obj, string key, string module, bool linear = false, bool wildcard = false)
    {
        if (Empty(obj, key)) return false;
        var targets = obj.GetProperty(key);
        if (targets.ValueKind != JsonValueKind.Array) throw new InvalidDataException(TensorProgram.Incomplete);
        foreach (var target in targets.EnumerateArray())
        {
            if (target.ValueKind != JsonValueKind.String) throw new InvalidDataException(TensorProgram.Incomplete);
            string pattern = target.GetString()!;
            if (pattern == module || linear && pattern == "Linear") return true;
            if (wildcard && pattern.Contains('*'))
            {
                if (pattern.IndexOf('*') != pattern.Length - 1)
                    throw new NotSupportedException("Unsupported ModelOpt ignore pattern.");
                if (module.AsSpan().StartsWith(pattern.AsSpan(0, pattern.Length - 1), StringComparison.Ordinal)) return true;
            }
            if (pattern.StartsWith("re:", StringComparison.Ordinal) &&
                Regex.IsMatch(module, "^(?:" + pattern[3..] + ")", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
                    TimeSpan.FromMilliseconds(100))) return true;
        }
        return false;
    }
}
