using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial record DecoderConfig
{
    /// <summary>Bind raw convolution, log-decay and grouped value heads, with or without a surrounding media tower.</summary>
    internal static DecoderConfig? TryFromDelta(JsonElement root, IReadOnlyCollection<WeightSlice> tensors,
        bool encoderOnly = false)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var text = root.TryGetProperty("text_config", out var nested) ? nested : root;
        if (text.ValueKind != JsonValueKind.Object || !text.TryGetProperty("linear_num_key_heads", out _)) return null;
        var map = tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
        const string embedding = "embed_tokens.weight";
        var prefixes = map.Keys.Where(k => k.EndsWith(embedding, StringComparison.Ordinal))
            .Select(k => k[..^embedding.Length])
            .Where(p => map.ContainsKey(p + "layers.0.input_layernorm.weight") ||
                map.ContainsKey(p + "layers.0.attn_hyper_connection.hc_norm.weight")).ToArray();
        if (prefixes.Length != 1) return null;
        string prefix = prefixes[0];
        int Read(string key) => text.GetProperty(key).GetInt32();
        int dim = Read("head_dim"), size = Read("linear_key_head_dim");
        int layers = Read("num_hidden_layers");
        var rope = text.TryGetProperty("rope_parameters", out var settings) && settings.ValueKind == JsonValueKind.Object
            ? settings : text;
        if (layers < 1 || layers > map.Count ||
            size != Read("linear_value_head_dim") ||
            text.TryGetProperty("attention_bias", out var bias) && bias.ValueKind == JsonValueKind.True ||
            text.TryGetProperty("hidden_act", out var activation) && activation.GetString() != "silu" ||
            rope.TryGetProperty("rope_type", out var type) && type.GetString() != "default")
            throw new NotSupportedException(TensorProgram.Unknown);
        string pattern = DeltaPattern(text, layers, prefix, map);
        int first = pattern.IndexOf('r');
        if (first < 0) return null;
        string attention = FormattableString.Invariant($"{prefix}layers.{first}.linear_attn.");
        bool joint = map.ContainsKey(attention + "in_proj_qkvz.weight");
        bool rates = map.ContainsKey(attention + "in_proj_ba.weight");
        double fraction = rope.TryGetProperty("partial_rotary_factor", out var part) ? part.GetDouble() :
            text.TryGetProperty("partial_rotary_factor", out part) ? part.GetDouble() : 1;
        bool channelsLast = map.TryGetValue(attention + "conv1d.weight", out var kernel) &&
            kernel.Dimensions is [_, > 1, 1];
        string? gate = text.TryGetProperty("output_gate_type", out var output) ? output.GetString() : null;
        if (gate is not (null or "silu" or "sigmoid")) throw new NotSupportedException(TensorProgram.Unknown);
        var geometry = new DeltaGeometry(pattern, Read("linear_num_key_heads"), Read("linear_num_value_heads"),
            size, Read("linear_conv_kernel_dim"), checked((int)(dim * fraction)), joint, rates)
        {
            Prefix = prefix, RawParameters = true, ChannelsLast = channelsLast, GroupedProjections = rates,
            Streams = ResidualStreams.Read(text, prefix, map), Index = GroupedKeyIndex.Read(text, pattern),
            SigmoidGate = gate == "sigmoid"
        };
        bool tied = text.TryGetProperty("tie_word_embeddings", out var declared) ?
            declared.GetBoolean() : !map.ContainsKey(WeightLayout.Output);
        bool routed = text.TryGetProperty("num_experts", out var experts) && experts.GetInt32() > 0 ||
            map.Keys.Any(k => k.StartsWith(prefix + "layers.", StringComparison.Ordinal) &&
                k.Contains(".experts.", StringComparison.Ordinal));
        int expansion = routed && !text.TryGetProperty("intermediate_size", out _)
            ? Read("moe_intermediate_size") : Read("intermediate_size");
        var config = new DecoderConfig
        {
            ModelType = "qwen3", NumHiddenLayers = layers, HiddenSize = Read("hidden_size"),
            IntermediateSize = expansion, HeadDim = dim, NumAttentionHeads = Read("num_attention_heads"),
            NumKeyValueHeads = Read("num_key_value_heads"), MaxPositionEmbeddings = Read("max_position_embeddings"),
            VocabSize = Read("vocab_size"), TieWordEmbeddings = tied,
            RopeTheta = rope.TryGetProperty("rope_theta", out var theta) ? theta.GetDouble() : 10000,
            RmsNormEps = text.GetProperty("rms_norm_eps").GetDouble(), Delta = geometry,
            Axes = RotaryAxes.Read(rope, geometry.RotaryChannels),
            EosTokenId = text.TryGetProperty("eos_token_id", out var eos) && eos.ValueKind != JsonValueKind.Null ? eos.Clone() : null
        };
        if (!encoderOnly) return routed ? BindExpertLayers(config, text, map) : config.BindWeights(map);

        // A feature extractor has no independent output matrix. The embedding-only
        // layout validates every tower weight and retains its exact storage type.
        // The block runner stops before any output projection can be evaluated.
        if (routed || geometry.Streams != null || geometry.Index != null)
            throw new NotSupportedException(TensorProgram.Unknown);
        return (config with { TieWordEmbeddings = true }).BindWeights(map);
    }

    private static string DeltaPattern(JsonElement text, int layers, string prefix, Dictionary<string, WeightSlice> map)
    {
        if (text.TryGetProperty("layer_types", out var list) && list.ValueKind != JsonValueKind.Null)
        {
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() != layers)
                throw new InvalidDataException(TensorProgram.Incomplete);
            // Some exports keep the generic attention label and attach a learned
            // key index to the individual layer. Infer it only from that layer.
            return new string(list.EnumerateArray().Select((e, layer) => e.GetString() switch
            {
                "linear_attention" => 'r',
                "full_attention" => HasIndex(layer) ? 'i' : 'a',
                "indexed_attention" => 'i',
                _ => throw new NotSupportedException(TensorProgram.Unknown)
            }).ToArray());
        }
        // Earlier checkpoints can declare the interval instead of a layer list.
        int interval = text.TryGetProperty("full_attention_interval", out var step) ? step.GetInt32() : 0;
        var result = new char[layers];
        for (int i = 0; i < layers; ++i)
        {
            string key = FormattableString.Invariant($"{prefix}layers.{i}.");
            bool recurrent = map.ContainsKey(key + "linear_attn.A_log");
            if (recurrent == map.ContainsKey(key + "self_attn.q_proj.weight") ||
                interval > 0 && recurrent == ((i + 1) % interval == 0))
                throw new InvalidDataException($"Ambiguous or inconsistent attention layout at layer {i}.");
            result[i] = recurrent ? 'r' : HasIndex(i) ? 'i' : 'a';
        }
        return new string(result);

        bool HasIndex(int layer) => map.ContainsKey(
            FormattableString.Invariant($"{prefix}layers.{layer}.self_attn.indexer.index_qk_proj.weight"));
    }
}
