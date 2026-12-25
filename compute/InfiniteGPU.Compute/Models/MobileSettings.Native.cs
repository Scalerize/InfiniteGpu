using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

internal sealed partial record MobileSettings
{
    internal int[]? Kernels { get; init; }

    private static MobileSettings Repeated(JsonElement config, JsonElement repeats, int count)
    {
        if (repeats.ValueKind != JsonValueKind.Array || !config.TryGetProperty("strides", out var strides) ||
            strides.ValueKind != JsonValueKind.Array || strides.GetArrayLength() != repeats.GetArrayLength() ||
            !config.TryGetProperty("kernel_sizes", out var kernels) || kernels.ValueKind != JsonValueKind.Array ||
            kernels.GetArrayLength() != repeats.GetArrayLength() || config.TryGetProperty("pooling_type", out var pooling) &&
            (pooling.ValueKind != JsonValueKind.String || pooling.GetString() != "mean"))
            throw Invalid();
        var activation = config.TryGetProperty("hidden_act", out var kind) ? Parse(kind) : MobileActivation.Silu;
        double scale = Positive(config, "depth_coefficient", 1);
        var steps = new int[count];
        var sides = new int[count];
        var skips = new bool[count];
        var padding = new ImagePadding[count];
        int offset = 0;
        for (int i = 0; i < repeats.GetArrayLength(); ++i)
        {
            double length = Math.Ceiling(scale * Integer(repeats[i]));
            int stride = Integer(strides[i]), kernel = Integer(kernels[i]);
            if (length < 1 || length > count - offset || stride is not (1 or 2) ||
                kernel < 1 || stride == 2 && kernel == 1) throw Invalid();
            for (int j = 0; j < (int)length; ++j)
            {
                steps[offset] = j == 0 ? stride : 1;
                skips[offset] = j > 0;
                sides[offset] = kernel;
                padding[offset++] = j == 0 && stride == 2 ? ImagePadding.EndBiased : ImagePadding.Centered;
            }
        }
        if (offset != count) throw Invalid();
        if (config.TryGetProperty("depthwise_padding", out var centered))
        {
            if (centered.ValueKind != JsonValueKind.Array) throw Invalid();
            foreach (var item in centered.EnumerateArray())
            {
                int i = Integer(item);
                if ((uint)i >= (uint)count) throw Invalid();
                padding[i] = ImagePadding.Centered;
            }
        }
        return new(steps, Enumerable.Repeat(activation, count).ToArray(), activation,
            ReadEpsilon(config, 1e-3), ImagePadding.EndBiased, false, false)
            { Paddings = padding, Skip = skips, Kernels = sides };
    }

    private static MobileSettings Inverted(JsonElement config, int count)
    {
        // This export flattens the groups, including the separable part of the stem.
        // Once the requested output stride is reached, dilation replaces each reduction.
        ReadOnlySpan<int> repeats = [1, 2, 3, 4, 3, 3, 1];
        ReadOnlySpan<int> strides = [1, 2, 2, 2, 1, 2, 1];
        var activation = config.TryGetProperty("hidden_act", out var kind) ? Parse(kind) : MobileActivation.Relu6;
        int target = config.TryGetProperty("output_stride", out var output) ? Integer(output) : 32;
        var steps = new int[count];
        var dilations = new int[count];
        int index = 0, current = 2, dilation = 1;
        for (int i = 0; i < repeats.Length; ++i)
        for (int j = 0; j < repeats[i]; ++j)
        {
            if (index >= count) throw Invalid();
            int stride = j == 0 ? strides[i] : 1;
            dilations[index] = dilation;
            steps[index++] = current == target ? 1 : stride;
            if (current == target) dilation *= stride;
            else current *= stride;
        }
        if (index != count || current != target) throw Invalid();
        bool same = !config.TryGetProperty("tf_padding", out var field) ||
            (field.ValueKind is JsonValueKind.True or JsonValueKind.False ? field.GetBoolean() : throw Invalid());
        return new(steps, Enumerable.Repeat(activation, count).ToArray(), activation,
            Positive(config, "layer_norm_eps", 1e-3), same ? ImagePadding.Same : ImagePadding.Centered, false, false)
            { Dilations = dilations, Kernels = Enumerable.Repeat(3, count).ToArray() };
    }

    private static int Integer(JsonElement field) => field.ValueKind == JsonValueKind.Number &&
        field.TryGetInt32(out int n) ? n : throw Invalid();

    private static double Positive(JsonElement source, string key, double fallback)
    {
        if (!source.TryGetProperty(key, out var value)) return fallback;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double n) && double.IsFinite(n) && n > 0
            ? n : throw Invalid();
    }
}
