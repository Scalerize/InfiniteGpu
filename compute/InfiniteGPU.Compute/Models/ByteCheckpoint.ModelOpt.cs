using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

internal sealed partial class ByteCheckpoint
{
    // ModelOpt static FP8 stores E4M3FN coefficients, weight_scale and input_scale.
    // Quantization divides by amax / 448. Dequantization multiplies by this scale.
    // The existing scalar FP8 reader and activation rounder implement both operations.
    private GroupedPacking ModelOpt(WeightSlice item, string prefix)
    {
        if (item.DType != "F8_E4M3" || item.Dimensions.Length != 2 || Text(_settings, "quant_algo") != "FP8")
            throw new NotSupportedException("Expected static ModelOpt FP8 linear projections.");
        var config = CompressionGroup(Module(item, prefix), true);
        if (!StaticFloat(config.GetProperty("weights")) || !config.TryGetProperty("input_activations", out var input) ||
            !StaticFloat(input))
            throw new NotSupportedException("Expected static FP8 tensor scales for both weights and activations.");
        var scale = Get(prefix + "weight_scale");
        var activation = Static(prefix + "input_scale", ActivationPrecision.E4M3);
        return new(8, (int)item.Dimensions[^1], scale.DType, PackingOrder.Fp8)
            { Scales = new(0, ScalarLayout(scale), activation) };

        static bool StaticFloat(JsonElement settings) =>
            settings.ValueKind == JsonValueKind.Object && Text(settings, "type") == "float" &&
            settings.TryGetProperty("num_bits", out var bits) && Positive(bits) == 8 &&
            settings.TryGetProperty("dynamic", out var mode) && mode.ValueKind == JsonValueKind.False &&
            (!settings.TryGetProperty("symmetric", out var symmetric) || symmetric.ValueKind == JsonValueKind.True) &&
            Text(settings, "strategy") is null or "tensor" && Empty(settings, "block_sizes") &&
            Empty(settings, "block_structure") && Empty(settings, "group_size") && Empty(settings, "axis");
    }
}
