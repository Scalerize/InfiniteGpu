using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

public sealed record LtxSchedule(bool Dynamic = false, bool Distilled = false)
{
    public static double Shift(long tokens) => 0.95 + (tokens - 1024) * (2.05 - 0.95) / (4096 - 1024);
    public static ReadOnlySpan<float> DistilledSigmas =>
        [1f, 0.99375f, 0.9875f, 0.98125f, 0.975f, 0.909375f, 0.725f, 0.421875f, 0f];

    internal static bool ExplicitTrajectory(JsonElement schedule)
    {
        if (!schedule.TryGetProperty("sigmas", out var levels) || levels.ValueKind == JsonValueKind.Null) return false;
        // A terminal zero may be appended by a FlowMatch scheduler.
        var known = DistilledSigmas;
        if (levels.ValueKind != JsonValueKind.Array || levels.GetArrayLength() < known.Length - 1 ||
            levels.GetArrayLength() > known.Length)
            throw new NotSupportedException("Unexpected audiovisual denoising timeline.");
        int i = 0;
        foreach (var level in levels.EnumerateArray())
            if (level.ValueKind != JsonValueKind.Number || !level.TryGetSingle(out var sigma) || sigma != known[i++])
                throw new NotSupportedException("Unsupported audiovisual denoising sigma.");
        return true;
    }
}

internal static partial class LtxDefinition
{
    private sealed record Manifest(JsonElement TextConfig)
    {
        [JsonPropertyName("_class_name")] public string Pipeline => "LTX2Pipeline";
        public string[] Transformer => ["diffusers", "LTX2VideoTransformer3DModel"];
        public string[] Vae => ["diffusers", "AutoencoderKLLTX2Video"];
        public string[] AudioVae => ["diffusers", "AutoencoderKLLTX2Audio"];
        public string[] TextEncoder => ["transformers", TextConfig.GetProperty("model_type").GetString() ==
            "gemma4_unified_text" ? "Gemma4UnifiedForConditionalGeneration" : "Gemma3ForConditionalGeneration"];
        public string[] Tokenizer => ["transformers", "GemmaTokenizerFast"];
        public string[] Scheduler => ["diffusers", "FlowMatchEulerDiscreteScheduler"];
        public string[] Connectors => ["diffusers", "LTX2TextConnectors"];
    }

    internal static JsonElement Describe(List<PipelineFile> files, WeightSlice[] weights,
        IReadOnlyDictionary<string, JsonElement> components, JsonElement? combined = null, bool calibrated = false,
        bool distilled = false)
    {
        var source = components["text_encoder"];
        string type = source.GetProperty("model_type").GetString() ?? "";
        var implementation = type switch
        {
            "gemma3" => "Gemma3ForConditionalGeneration",
            "gemma4_unified" => "Gemma4UnifiedForConditionalGeneration",
            _ => throw new NotSupportedException("Unsupported video prompt encoder.")
        };
        Check(source, ("architectures", new[] { implementation }));
        if (components.TryGetValue("index", out var index))
            Check(index, ("text_encoder", new[] { "transformers", implementation }));
        var raw = source.GetProperty("text_config");
        // Keep only fields consumed by the causal text implementation. In
        // particular a supplied encoder cannot inject a different module layout.
        Check(raw, ("model_type", type + "_text"));
        var config = JsonSerializer.SerializeToElement(raw.EnumerateObject().Where(p => p.Name is
            "model_type" or "hidden_size" or "num_hidden_layers" or "vocab_size" or "intermediate_size" or
            "num_attention_heads" or "num_key_value_heads" or "head_dim" or "query_pre_attn_scalar" or
            "attention_bias" or "mlp_bias" or "use_bidirectional_attention" or "hidden_activation" or
            "hidden_act" or "max_position_embeddings" or "rope_theta" or "rope_scaling" or "rope_parameters" or
            "rope_local_base_freq" or "layer_types" or "sliding_window" or "sliding_window_pattern" or
            "global_head_dim" or "num_global_key_value_heads" or "attention_k_eq_v" or "num_kv_shared_layers" or
            "use_double_wide_mlp" or "per_layer_config" or
            "_sliding_window_pattern" or "rms_norm_eps" or "attn_logit_softcapping" or "final_logit_softcapping")
            .ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal));
        var language = TensorSchema.BindTextTower(config, weights);
        var shape = Measure(weights.ToDictionary(w => w.Name, StringComparer.Ordinal));
        var codec = combined is { } state ? CheckState(state, shape, language.HiddenSize) :
            CheckLibrary(components, shape, language.HiddenSize, language.NumHiddenLayers + 1);
        if (combined == null) distilled = DistilledLibrary(components["scheduler"], shape);
        var manifest = ProjectionCalibration.Describe("model_index.json", new Manifest(config), calibrated);
        files.Add(manifest);
        files.Add(ComponentCheckpoint.Describe("text_encoder.config.json", language));
        files.Add(ProjectionCalibration.Describe("transformer.config.json", shape, calibrated));
        files.Add(ComponentCheckpoint.Describe("vae.config.json", codec));
        files.Add(ComponentCheckpoint.Describe("scheduler_config.json", new LtxSchedule(combined != null && !distilled, distilled)));
        return JsonElement.Parse(manifest.Content!);
    }

    internal static void Validate(LtxVideo plan, JsonElement language, JsonElement model, JsonElement codec,
        JsonElement schedule)
    {
        if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(plan.Language, ComponentCheckpoint.Encoding), language) ||
            ComponentCheckpoint.Read<LtxGeometry>(model) != plan.Transformer ||
            ComponentCheckpoint.Read<LtxSchedule>(schedule) is { Dynamic: true, Distilled: true })
            throw new NotSupportedException("The selected video components do not match the assembled program.");
        ComponentCheckpoint.Read<LtxVideoSettings>(codec).Validate(plan.Decoder);
    }

    internal static LtxGeometry Measure(IReadOnlyDictionary<string, WeightSlice> weights)
    {
        const string model = "transformer.", first = model + "transformer_blocks.0.";
        const string video = "connectors.video_connector.", audio = "connectors.audio_connector.";
        int layers = Count(model);
        int width = Size(model + "proj_in.weight"), latents = Size(model + "proj_out.weight");
        int heads = Size(first + "attn1.to_gate_logits.weight");
        int sound = Size(audio + "learnable_registers", 1);
        int soundHeads = Size(audio + "transformer_blocks.0.attn1.to_gate_logits.weight");
        int n = Count(video), m = Count(audio), registers = Size(video + "learnable_registers");
        int world = weights.ContainsKey(model + "world.proj_in.weight") ? Size(model + "world.proj_in.weight", 1) : 0;
        int samples = world == 0 ? Size(model + "audio_proj_out.weight") : 0;
        if (layers == 0 || n == 0 || m == 0 || width % (heads * 2L) != 0 ||
            width < 6 || sound % (soundHeads * 2L) != 0 || LtxGeometry.MaximumPrompt % registers != 0 ||
            world != 0 && Count(model + "world.") != layers)
            throw new NotSupportedException("Inconsistent audio, video or state attention heads.");
        return new(layers, width, heads, latents, sound, soundHeads, samples, n, m, registers, world)
        {
            VideoFeedBias = weights.ContainsKey(first + "ff.net.0.proj.bias"),
            AudioFeedBias = world != 0 || weights.ContainsKey(first + "audio_ff.net.0.proj.bias"),
            KeyframeEmbedding = weights.ContainsKey(model + "keyframes_abs_pos_embedding"),
            PromptTiming = weights.ContainsKey(model + "prompt_adaln.linear.weight")
        };

        int Count(string root) => weights.Keys.Count(k =>
            k.StartsWith(root + "transformer_blocks.", StringComparison.Ordinal) &&
            k.EndsWith(".attn1.to_q.weight", StringComparison.Ordinal));
        int Size(string key, int axis = 0) => weights.TryGetValue(key, out var item) &&
            item.Dimensions.Length > axis && item.Dimensions[axis] is > 0 and <= int.MaxValue
                ? (int)item.Dimensions[axis] : throw new NotSupportedException(TensorProgram.Incomplete);
    }
}
