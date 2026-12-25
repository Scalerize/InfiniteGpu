using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Strides and nonlinearities are not encoded in convolution tensors.
/// Read an explicit description first, then the conventions of standard stacks.</summary>
internal sealed partial record MobileSettings(int[] Strides, MobileActivation[] Activations, MobileActivation Activation,
    double Epsilon, ImagePadding Padding, bool HardGate, bool PoolFirst)
{
    internal ImagePadding[]? Paddings { get; init; }
    internal int[]? Dilations { get; init; }
    internal bool[]? Skip { get; init; }
    internal static MobileSettings Read(JsonElement config, int groups)
    {
        if (config.TryGetProperty("num_block_repeats", out var repeats)) return Repeated(config, repeats, groups);
        if (config.TryGetProperty("first_layer_is_expansion", out _)) return Inverted(config, groups);
        if (config.TryGetProperty("strides", out var strides))
        {
            if (strides.ValueKind != JsonValueKind.Array || strides.GetArrayLength() != groups ||
                !config.TryGetProperty("activations", out var activations) ||
                activations.ValueKind != JsonValueKind.Array || activations.GetArrayLength() != groups ||
                !config.TryGetProperty("hidden_act", out var activation))
                throw Invalid();
            return new(strides.EnumerateArray().Select(s => s.ValueKind == JsonValueKind.Number &&
                    s.TryGetInt32(out int n) && n is 1 or 2 ? n : throw Invalid()).ToArray(),
                activations.EnumerateArray().Select(Parse).ToArray(), Parse(activation), ReadEpsilon(config, 1e-5),
                Flag("same_padding") ? ImagePadding.Same : ImagePadding.Centered, Flag("hard_gate"), Flag("pool_first"));
        }
        if (!config.TryGetProperty("architecture", out var description) || description.ValueKind != JsonValueKind.String)
            throw Invalid();
        string name = description.GetString()!;
        bool same = name.StartsWith("tf_", StringComparison.Ordinal);
        if (same) name = name[3..];
        bool small = name.StartsWith("mobilenetv3_small_", StringComparison.Ordinal);
        bool inverted = small || name.StartsWith("mobilenetv3_large_", StringComparison.Ordinal);
        bool simple = name.StartsWith("mobilenetv2_", StringComparison.Ordinal) ||
            name.StartsWith("efficientnet_lite", StringComparison.Ordinal);
        bool efficient = name.StartsWith("efficientnet_b", StringComparison.Ordinal) ||
            name.StartsWith("efficientnet_l", StringComparison.Ordinal);
        bool fused = name.StartsWith("efficientnetv2_", StringComparison.Ordinal);
        if (!(simple || efficient || fused || inverted) || groups is not (6 or 7) ||
            !fused && groups != (small ? 6 : 7))
            throw Invalid();
        var act = inverted ? (name.Contains("minimal", StringComparison.Ordinal) ? MobileActivation.Relu :
            MobileActivation.HardSwish) : simple ? MobileActivation.Relu6 : MobileActivation.Silu;
        var nonlinearities = Enumerable.Repeat(act, groups).ToArray();
        if (inverted) Array.Fill(nonlinearities, MobileActivation.Relu, 0, small ? 2 : 3);
        int[] downsample = small ? [2, 2, 2, 1, 2, 1] : groups == 6 ? [1, 2, 2, 2, 1, 2] : [1, 2, 2, 2, 1, 2, 1];
        return new(downsample, nonlinearities, act, ReadEpsilon(config, same ? 1e-3 : 1e-5),
            same ? ImagePadding.Same : ImagePadding.Centered, inverted, inverted);

        bool Flag(string key) => config.TryGetProperty(key, out var item) &&
            (item.ValueKind is JsonValueKind.True or JsonValueKind.False ? item.GetBoolean() : throw Invalid());
    }

    private static double ReadEpsilon(JsonElement config, double fallback) => Positive(config, "batch_norm_eps", fallback);

    private static MobileActivation Parse(JsonElement field) => field.ValueKind == JsonValueKind.String
        ? field.GetString() switch
        {
            "silu" or "swish" => MobileActivation.Silu,
            "relu" => MobileActivation.Relu,
            "relu6" => MobileActivation.Relu6,
            "hard_swish" or "hardswish" => MobileActivation.HardSwish,
            _ => throw Invalid()
        } : throw Invalid();

    private static NotSupportedException Invalid() =>
        new("The mobile image tower requires declared group strides and supported activations.");
}
