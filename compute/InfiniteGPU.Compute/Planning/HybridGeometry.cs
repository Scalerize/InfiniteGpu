using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Scalar-only description of interleaved depthwise convolution, global and local attention.</summary>
public sealed record HybridGeometry(int Width, int Expansion, int Heads, int KeyValueHeads, int HeadWidth, int Positions,
    string Operators, int Kernel, int Window, double Epsilon, double Theta, double SlidingTheta, double RotaryFraction,
    double SlidingFraction, bool Gated, bool SandwichNorm, bool ConvolutionBias, bool Axial, int SpatialMerge)
{
    public bool ChannelsLast { get; init; }
    public int Layers => Operators.Length;
    public int WindowFor(int layer) => Operators[layer] == 's' ? Window : 0;

    public static HybridGeometry Read(JsonElement config, int windowOverride = 0, int? availableTensors = null)
    {
        static InvalidDataException Invalid() => new("Invalid hybrid block geometry.");
        int Integer(string key, int fallback = 0) => config.TryGetProperty(key, out var item) &&
            item.ValueKind != JsonValueKind.Null ? item.GetInt32() : fallback;
        static double Number(JsonElement json, string key, double fallback)
        {
            if (!json.TryGetProperty(key, out var item)) return fallback;
            double n = item.GetDouble();
            return double.IsFinite(n) ? n : throw Invalid();
        }
        bool Enabled(string key) => config.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.True;
        int layers = Integer("num_hidden_layers"), width = Integer("hidden_size");
        int heads = Integer("num_attention_heads"), keys = Integer("num_key_value_heads", heads);
        if (layers < 1 || width < 1 || heads < 1 || keys < 1 || heads % keys != 0 ||
            availableTensors < layers) throw Invalid();
        string operators = OperatorsFor(config, layers, windowOverride > 0, availableTensors);
        int kernel = Integer("conv_L_cache", Integer("conv_kernel_size"));
        int window = windowOverride > 0 ? windowOverride : Integer("sliding_window");
        int d = Integer("head_dim", width / heads), merge = Integer("spatial_merge_size", 1);
        int expansion = Integer("intermediate_size", Integer("block_ff_dim")), positions = Integer("max_position_embeddings", int.MaxValue);
        double epsilon = Number(config, "norm_eps", 1e-5);
        if (Enabled("block_auto_adjust_ff_dim"))
        {
            int multiple = Integer("block_multiple_of", 1);
            if (multiple < 1) throw Invalid();
            long adjusted = checked((long)(2L * expansion / 3 * Number(config, "block_ffn_dim_multiplier", 1)));
            expansion = checked((int)((adjusted + multiple - 1) / multiple * multiple));
        }
        var rope = config.TryGetProperty("rope_parameters", out var parameters) ? parameters : config;
        bool nested = rope.TryGetProperty("full_attention", out var full);
        if (!nested) full = rope;
        var local = rope.TryGetProperty("sliding_attention", out var slide) ? slide : full;
        bool axial = full.TryGetProperty("rope_type", out var kind) && kind.GetString() == "axial";
        static void ValidateRotation(JsonElement item)
        {
            if (item.TryGetProperty("rope_type", out var type) && type.GetString() is not ("axial" or "default"))
                throw new NotSupportedException("Unsupported hybrid rotary embedding.");
        }
        ValidateRotation(full);
        ValidateRotation(local);
        double theta = Number(full, "rope_theta", 10000), sliding = Number(local, "rope_theta", theta);
        double fraction = Number(full, "partial_rotary_factor", 1), shortFraction = Number(local, "partial_rotary_factor", 1);
        if (d < 1 || d % (axial ? 4 : 2) != 0 || (long)heads * d > int.MaxValue || merge < 1 ||
            positions < 1 || expansion < 1 || epsilon is <= 0 or >= 1 || theta < 1 || sliding < 1 ||
            fraction is < 0 or > 1 || shortFraction is < 0 or > 1 || windowOverride < 0 ||
            operators.Contains('s') && window < 1 || operators.Contains('c') && (kernel < 1 || axial && kernel % 2 == 0))
            throw Invalid();
        return new(width, expansion, heads, keys, d, positions, operators, kernel, window, epsilon, theta, sliding,
            fraction, shortFraction, nested, Enabled("use_sandwich_norm"), Enabled("conv_bias"), axial, merge);
    }

    private static string OperatorsFor(JsonElement config, int count, bool local, int? availableTensors)
    {
        if (config.TryGetProperty("layer_types", out var types) && types.ValueKind != JsonValueKind.Null)
        {
            if (types.ValueKind != JsonValueKind.Array || types.GetArrayLength() != count)
                throw new InvalidDataException("Invalid hybrid layer count.");
            return new(types.EnumerateArray().Select(t => t.GetString() switch
            {
                "conv" => 'c',
                "full_attention" => local ? 's' : 'f',
                "sliding_attention" => 's',
                _ => throw new NotSupportedException("Unsupported hybrid sequence operator.")
            }).ToArray());
        }
        // Older descriptions list only the attention indices. The tensor directory bounds
        // the allocation and every inferred convolution is verified against its actual filter.
        if (availableTensors == null || !config.TryGetProperty("full_attn_idxs", out var indices) ||
            indices.ValueKind != JsonValueKind.Array || indices.GetArrayLength() > count)
            throw new InvalidDataException("Missing hybrid operator layout.");
        var pattern = new char[count];
        Array.Fill(pattern, 'c');
        foreach (var item in indices.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out int i) ||
                (uint)i >= count || pattern[i] != 'c') throw new InvalidDataException("Invalid attention index.");
            pattern[i] = local ? 's' : 'f';
        }
        return new(pattern);
    }

    /// <summary>Retain convolution history and local K/V only for samples a future token can see.</summary>
    public long CacheElements(int layer, int context)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(context);
        long positions = Operators[layer] switch
        {
            'c' => Math.Min(Kernel - 1, context),
            's' => Window == 1 ? 0 : Math.Min(Window, context),
            _ => context
        };
        return checked(positions * (Operators[layer] == 'c' ? Width : 2L * KeyValueHeads * HeadWidth));
    }
}
