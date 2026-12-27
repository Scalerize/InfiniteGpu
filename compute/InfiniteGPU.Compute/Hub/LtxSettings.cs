using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Hub;

internal static partial class LtxDefinition
{
    private static void Check(JsonElement component, params (string Name, object Value)[] fields)
    {
        if (component.ValueKind != JsonValueKind.Object)
            throw new NotSupportedException(TensorProgram.Incomplete);
        foreach (var (name, value) in fields)
            if (!component.TryGetProperty(name, out var item) || !JsonElement.DeepEquals(item, JsonSerializer.SerializeToElement(value)))
                throw new NotSupportedException($"Unsupported audiovisual component parameter {name}.");
    }

    private static LtxVideoSettings CheckLibrary(IReadOnlyDictionary<string, JsonElement> components,
        LtxGeometry shape, int caption, int captures)
    {
        int depth = shape.Width / shape.Heads, sound = shape.AudioWidth / shape.AudioHeads;
        var codec = ComponentCheckpoint.Read<LtxVideoSettings>(components["vae"]);
        Check(components["transformer"], ("_class_name", "LTX2VideoTransformer3DModel"),
            ("activation_fn", "gelu-approximate"), ("num_layers", shape.Layers), ("attention_bias", true),
            ("attention_out_bias", true), ("num_attention_heads", shape.Heads), ("attention_head_dim", depth),
            ("audio_num_attention_heads", shape.AudioHeads), ("audio_attention_head_dim", sound),
            ("in_channels", shape.Latents), ("out_channels", shape.Latents),
            ("audio_in_channels", shape.AudioChannels), ("audio_out_channels", shape.AudioChannels),
            ("cross_attention_dim", shape.Width), ("audio_cross_attention_dim", shape.AudioWidth),
            ("norm_eps", 1e-6), ("norm_elementwise_affine", false), ("qk_norm", "rms_norm_across_heads"),
            ("patch_size", 1), ("patch_size_t", 1), ("audio_patch_size", 1), ("audio_patch_size_t", 1),
            ("rope_type", "split"), ("rope_double_precision", true), ("rope_theta", 10000),
            ("pos_embed_max_pos", 20), ("audio_pos_embed_max_pos", 20), ("base_height", 2048), ("base_width", 2048),
            ("causal_offset", 1), ("audio_hop_length", 160), ("audio_sampling_rate", 16000), ("audio_scale_factor", 4),
            ("timestep_scale_multiplier", 1000), ("cross_attn_timestep_scale_multiplier", 1000),
            ("gated_attn", true), ("audio_gated_attn", true), ("cross_attn_mod", true), ("audio_cross_attn_mod", true),
            ("use_prompt_embeddings", false),
            ("vae_scale_factors", new[] { codec.TemporalCompressionRatio, codec.SpatialCompressionRatio, codec.SpatialCompressionRatio }));
        // With use_prompt_embeddings disabled only the connectors consume the
        // language width. The denoiser may keep its default caption_channels.
        CheckModulation(components["transformer"], shape);
        Check(components["connectors"], ("_class_name", "LTX2TextConnectors"),
            ("caption_channels", caption), ("text_proj_in_factor", captures), ("per_modality_projections", true),
            ("proj_bias", true), ("video_hidden_dim", shape.Width), ("audio_hidden_dim", shape.AudioWidth),
            ("video_connector_num_layers", shape.Connectors), ("audio_connector_num_layers", shape.AudioConnectors),
            ("video_connector_num_attention_heads", shape.Heads), ("video_connector_attention_head_dim", depth),
            ("audio_connector_num_attention_heads", shape.AudioHeads), ("audio_connector_attention_head_dim", sound),
            ("video_connector_num_learnable_registers", shape.Registers), ("audio_connector_num_learnable_registers", shape.Registers),
            ("audio_gated_attn", true), ("video_gated_attn", true), ("rope_type", "split"),
            ("rope_double_precision", true), ("connector_rope_base_seq_len", 4096), ("rope_theta", 10000));
        var audio = components["audio_vae"];
        Check(audio, ("_class_name", "AutoencoderKLLTX2Audio"), ("sample_rate", 16000), ("mel_hop_length", 160),
            ("latent_channels", 8));
        if ((long)audio.GetProperty("mel_bins").GetInt32() * audio.GetProperty("latent_channels").GetInt32()
            != shape.AudioChannels * 4L)
            throw new NotSupportedException("Audio patches differ from the denoiser.");
        return codec;
    }

    private static bool DistilledLibrary(JsonElement schedule, LtxGeometry shape)
    {
        Check(schedule, ("_class_name", "FlowMatchEulerDiscreteScheduler"),
            ("num_train_timesteps", 1000), ("time_shift_type", "exponential"), ("stochastic_sampling", false),
            ("invert_sigmas", false), ("use_karras_sigmas", false), ("use_beta_sigmas", false),
            ("use_exponential_sigmas", false));
        bool declared = LtxSchedule.ExplicitTrajectory(schedule);
        if (!declared && schedule.GetProperty("use_dynamic_shifting").GetBoolean())
        {
            Check(schedule, ("shift_terminal", .1), ("max_shift", 2.05));
            return false;
        }
        // A generic linear scheduler alone does not establish distillation.
        // Require the published transformer layout as well as an unshifted clock.
        Check(schedule, ("shift", 1), ("use_dynamic_shifting", false));
        if (!declared && (!shape.KeyframeEmbedding || shape.VideoFeedBias) ||
            schedule.GetProperty("shift_terminal").ValueKind != JsonValueKind.Null)
            throw new NotSupportedException("The selected video library needs an explicit supported schedule.");
        return true;
    }

    private static void CheckModulation(JsonElement model, LtxGeometry shape)
    {
        bool Option(string key, bool fallback) => model.TryGetProperty(key, out var item) ? item.GetBoolean() : fallback;
        if (Option("ff_bias", true) != shape.VideoFeedBias || Option("audio_ff_bias", true) != shape.AudioFeedBias ||
            Option("use_keyframes_abs_pos_embedding", false) != shape.KeyframeEmbedding ||
            Option("use_prompt_adaln_single", true) != shape.PromptTiming)
            throw new NotSupportedException("The denoiser projections disagree with its declared modulation.");
    }

    private static LtxVideoSettings CheckState(JsonElement state, LtxGeometry shape, int caption)
    {
        int depth = shape.Width / shape.Heads, sound = shape.AudioWidth / shape.AudioHeads;
        CheckModulation(state.GetProperty("transformer"), shape);
        Check(state.GetProperty("transformer"), ("_class_name", "AVTransformer3DModel"),
            ("activation_fn", "gelu-approximate"), ("num_layers", shape.Layers), ("attention_bias", true),
            ("attention_type", "default"), ("num_attention_heads", shape.Heads), ("attention_head_dim", depth),
            ("audio_num_attention_heads", shape.AudioHeads), ("audio_attention_head_dim", sound),
            ("in_channels", shape.Latents), ("out_channels", shape.Latents), ("caption_channels", caption),
            ("cross_attention_dim", shape.Width), ("audio_cross_attention_dim", shape.AudioWidth),
            ("norm_eps", 1e-6), ("norm_elementwise_affine", false), ("qk_norm", "rms_norm"),
            ("rope_type", "split"), ("frequencies_precision", "float64"), ("positional_embedding_theta", 10000),
            ("positional_embedding_max_pos", new[] { 20, 2048, 2048 }), ("audio_positional_embedding_max_pos", new[] { 20 }),
            ("connector_positional_embedding_max_pos", new[] { 4096 }), ("text_encoder_norm_type", "per_token_rms"),
            ("connector_num_layers", shape.Connectors), ("connector_num_attention_heads", shape.Heads),
            ("connector_attention_head_dim", depth), ("connector_num_learnable_registers", shape.Registers),
            ("audio_connector_num_attention_heads", shape.AudioHeads), ("audio_connector_attention_head_dim", sound),
            ("timestep_scale_multiplier", 1000), ("av_ca_timestep_scale_multiplier", 1000),
            ("use_audio_video_cross_attention", true), ("apply_gated_attention", true), ("cross_attention_adaln", true),
            ("connector_apply_gated_attention", true), ("use_middle_indices_grid", true), ("causal_temporal_positioning", true));
        if (shape.Connectors != shape.AudioConnectors ||
            shape.WorldChannels == 0 && state.GetProperty("transformer").GetProperty("audio_out_channels").GetInt32() != shape.AudioChannels)
            throw new NotSupportedException(TensorProgram.Incomplete);
        Check(state.GetProperty("scheduler"), ("_class_name", "RectifiedFlowScheduler"), ("num_train_timesteps", 1000));
        if (shape.WorldChannels == 0)
        {
            var audio = state.GetProperty("audio_vae");
            var parameters = audio.GetProperty("model").GetProperty("params");
            Check(parameters, ("sampling_rate", 16000));
            Check(parameters.GetProperty("ddconfig"), ("z_channels", 8), ("mel_bins", shape.AudioChannels / 2));
            Check(audio.GetProperty("preprocessing").GetProperty("stft"), ("hop_length", 160));
        }
        return DecodeVae(state.GetProperty("vae"));
    }

    private static LtxVideoSettings DecodeVae(JsonElement config)
    {
        Check(config, ("_class_name", "CausalVideoAutoencoder"), ("dims", 3), ("norm_layer", "pixel_norm"),
            ("out_channels", 3), ("use_quant_conv", false), ("timestep_conditioning", false));
        var blocks = config.GetProperty("decoder_blocks");
        if (blocks.ValueKind != JsonValueKind.Array || blocks.GetArrayLength() is < 3 or > 25 ||
            blocks.GetArrayLength() % 2 == 0) throw new NotSupportedException(TensorProgram.Incomplete);
        int n = blocks.GetArrayLength() / 2;
        int patch = config.GetProperty("patch_size").GetInt32();
        int scale = patch, temporal = 1, channels = config.GetProperty("decoder_base_channels").GetInt32();
        int[] widths = new int[n], factors = new int[n], counts = new int[n + 1];
        string[] types = new string[n];
        for (int i = 0; i <= n; ++i)
        {
            var layer = blocks[2 * i];
            if (layer[0].GetString() != "res_x") throw new NotSupportedException(TensorProgram.Incomplete);
            counts[i] = layer[1].GetProperty("num_layers").GetInt32();
            if (i == n) break;
            var resize = blocks[2 * i + 1];
            string kind = resize[0].GetString() switch
            {
                "compress_time" => "temporal", "compress_space" => "spatial", "compress_all" => "spatiotemporal",
                _ => throw new NotSupportedException("Unknown video decoder scaling.")
            };
            types[n - i - 1] = kind;
            factors[i] = resize[1].GetProperty("multiplier").GetInt32();
            widths[i] = channels = checked(channels * factors[i]);
            if (kind != "temporal") scale = checked(scale * 2);
            if (kind != "spatial") temporal = checked(temporal * 2);
        }
        return new()
        {
            Kind = "AutoencoderKLLTX2Video", LatentChannels = config.GetProperty("latent_channels").GetInt32(),
            OutChannels = 3, PatchSize = patch, PatchSizeT = 1, DecoderBlockOutChannels = widths,
            DecoderLayersPerBlock = counts, DecoderInjectNoise = new bool[n + 1],
            DecoderSpatioTemporalScaling = Enumerable.Repeat(true, n).ToArray(),
            DecoderCausal = config.GetProperty("causal_decoder").GetBoolean(),
            DecoderSpatialPaddingMode = config.GetProperty("spatial_padding_mode").GetString()!,
            UpsampleType = types, UpsampleFactor = factors, UpsampleResidual = new bool[n],
            SpatialCompressionRatio = scale, TemporalCompressionRatio = temporal,
            ScalingFactor = config.GetProperty("scaling_factor").GetDouble()
        };
    }
}
