using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial record DecoderConfig
{
    public LatentAttentionGeometry? Latent { get; init; }

    internal static DecoderConfig? BindLatent(JsonElement root, Dictionary<string, WeightSlice> tensors)
    {
        var text = root.TryGetProperty("text_config", out var nested) ? nested : root;
        if (text.ValueKind != JsonValueKind.Object || !text.TryGetProperty("kv_lora_rank", out _)) return null;
        const string first = "layers.0.self_attn.kv_a_proj_with_mqa.weight";
        var roots = tensors.Keys.Where(k => k.EndsWith(first, StringComparison.Ordinal))
            .Select(k => k[..^first.Length]).Where(p => tensors.ContainsKey(p + "embed_tokens.weight")).ToArray();
        if (roots.Length == 0) return null;
        if (roots.Length != 1) throw new InvalidDataException(TensorProgram.Incomplete);
        string prefix = roots[0], layers = prefix + "layers.";
        string head = tensors.ContainsKey(prefix + WeightLayout.Output) ? prefix + WeightLayout.Output : WeightLayout.Output;
        int depth = Number("num_hidden_layers"), rotary = Number("qk_rope_head_dim");
        int content = Number("qk_nope_head_dim"), width = checked(content + rotary);
        if (depth < 1 || depth > tensors.Count || Number("qk_head_dim", width) != width)
            throw new InvalidDataException(TensorProgram.Incomplete);
        var config = ExpertDescription(text);
        var rope = config.RopeParameters ?? config.RopeScaling ?? text;
        if (config.LayerTypes != null && (config.LayerTypes.Length != depth ||
            config.LayerTypes.Any(t => t is not ("full_attention" or "indexed_attention"))) ||
            config.UseSlidingWindow || config.Scaling() is { Kind: not ("linear" or "yarn") } ||
            config.RotationWidth() != null || config.Delta != null || config.Experts != null ||
            config.Storage != null || config.Latent != null || config.Residuals != null || config.Hybrid != null)
            throw new NotSupportedException(TensorProgram.Unknown);

        bool schedule = text.TryGetProperty("indexer_types", out var list) && list.ValueKind != JsonValueKind.Null;
        if (schedule && (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() != depth))
            throw new InvalidDataException("Invalid layer index schedule.");
        var pattern = new char[depth];
        for (int i = 0; i < depth; i++)
        {
            bool hasIndex = tensors.ContainsKey(FormattableString.Invariant($"{layers}{i}.self_attn.indexer.wq_b.weight"));
            string? mode = schedule ? list[i].GetString() : null;
            pattern[i] = mode switch
            {
                "shared" when !hasIndex => 's',
                "full" or null when hasIndex => 'i',
                null when !schedule && config.LayerTypes?[i] != "indexed_attention" => 'f',
                _ => throw new InvalidDataException($"Missing or unexpected indexer at layer {i}.")
            };
        }
        GroupedKeyIndex? index = pattern.Contains('i') ? new(Number("index_n_heads"),
            Number("index_head_dim"), 1, Number("index_topk")) : null;
        if (index == null && Number("index_topk", 0) > 0) throw new InvalidDataException("Missing attention index.");
        DecoderLoop? loop = null;
        if (text.TryGetProperty("loop_layers", out _) || text.TryGetProperty("loop_cycles", out _))
        {
            int start = Number("loop_prelude_layers"), length = Number("loop_layers"), cycles = Number("loop_cycles");
            if ((long)start + length + Number("loop_coda_layers", depth - start - length) != depth ||
                cycles < 1 || cycles > tensors.Count / 2)
                throw new InvalidDataException("Invalid decoder loop regions.");
            string gates = tensors.ContainsKey("loop_region_gate_1_0.weight") ? "loop_region_gate_1_" : prefix + "loop_damp_gates.";
            loop = new(start, length, cycles, Number("loop_swa_window"), gates);
            loop.Validate(depth);
        }
        if ((index != null || loop != null) && config.Scaling() is { Kind: "yarn" })
            throw new NotSupportedException(TensorProgram.Unknown);

        bool interleave = Flag("rope_interleave", Flag("rope_interleaved", true));
        var geometry = new LatentAttentionGeometry(Number("q_lora_rank", 0), Number("kv_lora_rank"), content,
            rotary, Number("v_head_dim"), interleave, index, new string(pattern),
            Flag("indexer_rope_interleave", interleave), loop) { PredictionLayers = Number("num_nextn_predict_layers", 0) };
        var axes = RotaryAxes.Read(rope, rotary);
        if (axes != null && !rope.TryGetProperty("mrope_interleaved", out _) && interleave)
            axes = axes with { RoundRobin = true };
        config = config with
        {
            ModelType = LatentAttentionGeometry.Implementation, Latent = geometry, Tower = new(prefix, head),
            HeadDim = width, LayerTypes = null, RopeInterleaved = false, Axes = axes,
            TieWordEmbeddings = Flag("tie_word_embeddings", !tensors.ContainsKey(head)),
            EosTokenId = config.EosTokenId ?? (root.TryGetProperty("eos_token_id", out var eos) ? eos.Clone() : null)
        };
        bool routed = Number("n_routed_experts", 0) > 0 || tensors.Keys.Any(key =>
            key.StartsWith(layers, StringComparison.Ordinal) && key.EndsWith(".mlp.gate.weight", StringComparison.Ordinal)
            && !config.IsPredictionLayer(key));
        if (routed) config = BindExpertLayers(config, text, tensors);
        else
        {
            CheckExpertPattern(text, new string('d', depth));
            config = config.BindWeights(tensors);
        }

        // The extra prediction head is optional for autoregressive generation.
        // Never treat it as another decoder block or drop unrecognized attention weights.
        var actual = tensors.Keys.Where(k => k.StartsWith(layers, StringComparison.Ordinal) && !config.IsPredictionLayer(k) ||
            k.StartsWith("loop_region_gate_", StringComparison.Ordinal) ||
            k.StartsWith(prefix + "loop_damp_gates.", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        foreach (var weight in WeightLayout.Enumerate(config.Shape, new(0, depth), false)) actual.Remove(weight.Name);
        if (actual.Count != 0) throw new NotSupportedException($"Unrecognized decoder parameter {actual.First()}.");
        return config;

        int Number(string name, int? fallback = null) =>
            text.TryGetProperty(name, out var item) && item.ValueKind != JsonValueKind.Null
                ? item.GetInt32() : fallback ?? throw new InvalidDataException($"Missing {name}.");
        bool Flag(string name, bool fallback) =>
            text.TryGetProperty(name, out var item) && item.ValueKind != JsonValueKind.Null ? item.GetBoolean() : fallback;
    }

    private bool IsPredictionLayer(string key) => Latent is { PredictionLayers: > 0 } latent &&
        PipelineNetwork.Layer(key, Tower!.Root + "layers.") is int index &&
        (uint)(index - NumHiddenLayers) < latent.PredictionLayers;
}
