namespace InfiniteGPU.Compute.Hub;

/// <summary>Normalize exported dictionaries without copying parameter data. A renderer
/// overlay replaces a complete self-attention branch. It cannot replace arbitrary keys.</summary>
internal static class LtxState
{
    internal static readonly ComponentCheckpoint Language = new("text_encoder",
        new ComponentState("text_encoder", Text));
    internal static readonly ComponentCheckpoint World = new("world",
        new ComponentState("transformer.world", Transformer));
    internal static readonly ComponentCheckpoint Overlay = new("overlay",
        new ComponentState("transformer", key => SelfAttention(key) ? Transformer(key) :
            key is "vjepa_patchify_proj.weight" or "vjepa_patchify_proj.bias" ? key :
            throw new NotSupportedException("The state renderer contains an unexpected substitution.")));

    internal static ComponentCheckpoint Combined(bool world) => new("av",
        new ComponentState("", key => CombinedName(key, world)));

    private static string Text(string key)
    {
        foreach (string prefix in new[] { "language_model.model.", "model.language_model.", "model." })
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string name = key[prefix.Length..];
            if (name is "embed_tokens.weight" or "norm.weight" || name.StartsWith("layers.", StringComparison.Ordinal))
                return name;
        }
        return "unused." + key;
    }

    private static bool SelfAttention(string key) =>
        key.StartsWith("transformer_blocks.", StringComparison.Ordinal) && key.Contains(".attn1.", StringComparison.Ordinal);

    private static string CombinedName(string raw, bool world)
    {
        const string prefix = "model.diffusion_model.";
        if (raw.EndsWith(".comfy_quant", StringComparison.Ordinal)) return "unused." + raw;
        if (raw.StartsWith("vae.decoder.", StringComparison.Ordinal)) return Codec(raw);
        if (raw is "vae.per_channel_statistics.mean-of-means" or "vae.per_channel_statistics.std-of-means")
            return raw.EndsWith("mean-of-means", StringComparison.Ordinal) ? "vae.latents_mean" : "vae.latents_std";
        string key = raw.StartsWith(prefix, StringComparison.Ordinal) ? raw[prefix.Length..] : raw;
        if (key.StartsWith("text_embedding_projection.", StringComparison.Ordinal))
        {
            const string text = "text_embedding_projection.";
            string source = key[text.Length..];
            if (source.StartsWith("audio_aggregate_embed.", StringComparison.Ordinal))
                return "connectors.audio_text_proj_in." + source["audio_aggregate_embed.".Length..];
            if (source.StartsWith("video_aggregate_embed.", StringComparison.Ordinal))
                return "connectors.video_text_proj_in." + source["video_aggregate_embed.".Length..];
            throw new NotSupportedException("An unsupported language projection was declared.");
        }
        if (!raw.StartsWith(prefix, StringComparison.Ordinal)) return "unused." + raw;
        if (key.StartsWith("audio_embeddings_connector.", StringComparison.Ordinal) ||
            key.StartsWith("video_embeddings_connector.", StringComparison.Ordinal))
            return "connectors." + Names(key.Replace("_embeddings_connector.", "_connector.", StringComparison.Ordinal)
                .Replace(".transformer_1d_blocks.", ".transformer_blocks.", StringComparison.Ordinal));
        if (world && (SelfAttention(key) || key.StartsWith("audio_", StringComparison.Ordinal) ||
            key.StartsWith("av_ca_", StringComparison.Ordinal) || key.Contains(".audio_", StringComparison.Ordinal) ||
            key.Contains(".video_to_audio_attn.", StringComparison.Ordinal) ||
            key.Contains(".scale_shift_table_a2v_ca_", StringComparison.Ordinal))) return "unused." + raw;
        return "transformer." + Transformer(key);
    }

    private static string Names(string key) => key.Replace(".q_norm.", ".norm_q.", StringComparison.Ordinal)
        .Replace(".k_norm.", ".norm_k.", StringComparison.Ordinal);

    // The exported module map is also used in reverse for low-rank
    // projections. Only a declared prefix may change, never a layer number.
    private static readonly Dictionary<string, string> Modules = new(StringComparer.Ordinal)
    {
        ["patchify_proj"] = "proj_in",
        ["audio_patchify_proj"] = "audio_proj_in",
        ["adaln_single"] = "time_embed",
        ["audio_adaln_single"] = "audio_time_embed",
        ["prompt_adaln_single"] = "prompt_adaln",
        ["audio_prompt_adaln_single"] = "audio_prompt_adaln",
        ["av_ca_video_scale_shift_adaln_single"] = "av_cross_attn_video_scale_shift",
        ["av_ca_audio_scale_shift_adaln_single"] = "av_cross_attn_audio_scale_shift",
        ["av_ca_a2v_gate_adaln_single"] = "av_cross_attn_video_a2v_gate",
        ["av_ca_v2a_gate_adaln_single"] = "av_cross_attn_audio_v2a_gate"
    };

    private static readonly Dictionary<string, string> NativeModules =
        Modules.ToDictionary(p => p.Value, p => p.Key, StringComparer.Ordinal);

    internal static string? OriginalProjection(string module)
    {
        int dot = module.IndexOf('.');
        if (dot < 0) dot = module.Length;
        return NativeModules.TryGetValue(module[..dot], out string? original) ? original + module[dot..] : null;
    }

    private static string Transformer(string key)
    {
        int dot = key.IndexOf('.');
        if (dot < 0) return key;
        string module = key[..dot];
        string stem = Modules.GetValueOrDefault(module, module);
        return stem + Names(key[dot..])
            .Replace(".scale_shift_table_a2v_ca_video", ".video_a2v_cross_attn_scale_shift_table", StringComparison.Ordinal)
            .Replace(".scale_shift_table_a2v_ca_audio", ".audio_a2v_cross_attn_scale_shift_table", StringComparison.Ordinal);
    }

    private static string Codec(string key)
    {
        const string path = "vae.decoder.up_blocks.";
        if (!key.StartsWith(path, StringComparison.Ordinal)) return key;
        int split = key.IndexOf('.', path.Length);
        if (split <= path.Length || !int.TryParse(key.AsSpan(path.Length, split - path.Length),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int index) ||
            index is < 0 or > 24)
            throw new InvalidDataException("Invalid decoder block.");
        string stage = index == 0 ? "mid_block" : (index & 1) == 1
            ? $"up_blocks.{index / 2}.upsamplers.0" : $"up_blocks.{index / 2 - 1}";
        return "vae.decoder." + stage + key[split..].Replace(".res_blocks.", ".resnets.", StringComparison.Ordinal);
    }
}
