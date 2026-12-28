using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static InfiniteGPU.Compute.Hub.ComponentCheckpoint;

namespace InfiniteGPU.Compute.Hub;

internal static class GlyphVideoDefinition
{
    internal static readonly ComponentCheckpoint Autoencoder =
        new("vae", new ComponentState("vae", MapDecoder));

    private static string MapDecoder(string name)
    {
        if (!name.StartsWith("decoder.", StringComparison.Ordinal)) return name;
        string key = name.Replace(".mid.block_1.", ".mid_block.resnets.0.", StringComparison.Ordinal)
            .Replace(".mid.block_2.", ".mid_block.resnets.1.", StringComparison.Ordinal)
            .Replace(".mid.attn_1.", ".mid_block.attentions.0.", StringComparison.Ordinal)
            .Replace(".up.", ".up_blocks.", StringComparison.Ordinal)
            .Replace(".block.", ".resnets.", StringComparison.Ordinal)
            .Replace(".upsample.", ".upsamplers.0.", StringComparison.Ordinal);
        return key.Replace(".q.", ".to_q.", StringComparison.Ordinal)
            .Replace(".k.", ".to_k.", StringComparison.Ordinal).Replace(".v.", ".to_v.", StringComparison.Ordinal);
    }

    internal static JsonElement Describe(List<PipelineFile> files, IReadOnlyDictionary<string, JsonElement> components)
    {
        var block = components["transformer"];
        var vae = components["vae"];
        var clock = components["scheduler"];
        if (block.GetProperty("_class_name").GetString() != "HunyuanVideo_1_5_DiffusionTransformer" ||
            block.GetProperty("ideal_task").GetString() != "t2v" ||
            block.GetProperty("ideal_resolution").GetString() != "480p" ||
            !block.GetProperty("glyph_byT5_v2").GetBoolean() || !block.GetProperty("concat_condition").GetBoolean() ||
            block.GetProperty("guidance_embed").GetBoolean() || block.GetProperty("use_meanflow").GetBoolean() ||
            !block.GetProperty("qk_norm").GetBoolean() || block.GetProperty("qk_norm_type").GetString() != "rms" ||
            !block.GetProperty("qkv_bias").GetBoolean() || !block.GetProperty("use_attention_mask").GetBoolean() ||
            !block.GetProperty("use_cond_type_embedding").GetBoolean() ||
            block.GetProperty("text_projection").GetString() != "single_refiner" ||
            block.GetProperty("mlp_act_type").GetString() != "gelu_tanh" ||
            block.GetProperty("text_pool_type").ValueKind != JsonValueKind.Null ||
            block.GetProperty("is_reshape_temporal_channels").GetBoolean() ||
            block.GetProperty("patch_size").Deserialize<int[]>() is not [1, 1, 1] ||
            vae.GetProperty("_class_name").GetString() != "AutoencoderKLConv3D" ||
            vae.GetProperty("shift_factor").ValueKind != JsonValueKind.Null ||
            clock.GetProperty("_class_name").GetString() != "FlowMatchDiscreteScheduler" ||
            !clock.GetProperty("reverse").GetBoolean() || clock.GetProperty("use_flux_shift").GetBoolean() ||
            clock.GetProperty("solver").GetString() != "euler")
            throw new NotSupportedException("The selected denoiser requires a different conditioning or sampling rule.");
        int heads = block.GetProperty("heads_num").GetInt32(), width = block.GetProperty("hidden_size").GetInt32();
        if (heads < 1 || width < 1 || width % heads != 0) throw new NotSupportedException(TensorProgram.Incomplete);
        var glyph = components["text_encoder_2"];
        var language = CausalPromptSettings.VisualLanguage(components["text_encoder"], "qwen2_5_vl_text");
        var transformer = new DualStreamSettings
        {
            Model = "HunyuanVideo15Transformer3DModel", NativeShiftFirst = true,
            NumAttentionHeads = heads, AttentionHeadDim = width / heads, PatchSize = 1,
            NumLayers = block.GetProperty("mm_double_blocks_depth").GetInt32(),
            NumSingleLayers = block.GetProperty("mm_single_blocks_depth").GetInt32(),
            InChannels = checked(2 * block.GetProperty("in_channels").GetInt32() + 1),
            OutChannels = block.GetProperty("out_channels").GetInt32(),
            TextEmbedDim = block.GetProperty("text_states_dim").GetInt32(),
            TextEmbed2Dim = glyph.GetProperty("d_model").GetInt32(),
            ImageEmbedDim = block.GetProperty("vision_states_dim").GetInt32(),
            RopeAxesDim = block.GetProperty("rope_dim_list").Deserialize<int[]>()!,
            RopeTheta = block.GetProperty("rope_theta").GetDouble(),
            MlpRatio = block.GetProperty("mlp_width_ratio").GetDouble(), TaskType = "t2v", GuidanceEmbeds = false
        };
        var codec = Read<CausalVideoSettings>(vae) with
        {
            Model = "AutoencoderKLHunyuanVideo15",
            SpatialCompressionRatio = vae.GetProperty("ffactor_spatial").GetInt32(),
            TemporalCompressionRatio = vae.GetProperty("ffactor_temporal").GetInt32()
        };
        var index = DualStreamDefinition.WithHeads(components["index"], components["text_encoder"], glyph);
        files.Add(ComponentCheckpoint.Describe<object>("model_index.json", index));
        files.Add(ComponentCheckpoint.Describe("text_encoder.config.json", language));
        files.Add(ComponentCheckpoint.Describe<object>("text_encoder_2.config.json", glyph));
        files.Add(ComponentCheckpoint.Describe("transformer.config.json", transformer));
        files.Add(ComponentCheckpoint.Describe("vae.config.json", codec));
        files.Add(ComponentCheckpoint.Describe("scheduler_config.json", new Dictionary<string, object>
        {
            ["_class_name"] = "FlowMatchEulerDiscreteScheduler", ["shift"] = clock.GetProperty("shift").GetDouble(),
            ["num_train_timesteps"] = clock.GetProperty("num_train_timesteps").GetInt32()
        }));
        return index;
    }

    internal static void Validate(DenoisingStack path, DualStreamVideo video, Dictionary<string, WeightSlice> weights,
        JsonElement language, JsonElement glyph, DualStreamSettings transformer, CausalVideoSettings codec)
    {
        var prompt = CausalPromptSettings.VisualLanguage(language, "qwen2_5_vl_text");
        prompt.ValidateDimensions(path, weights[path.Embedding].Dimensions[0], video.KeyValueWidth,
            DualStreamVideo.SkipLayers, DualStreamVideo.GlyphPrefix + DualStreamVideo.GlyphPrompt, allowBias: true);
        if (language.TryGetProperty("use_sliding_window", out var sliding) && sliding.GetBoolean() ||
            language.TryGetProperty("layer_types", out var kinds) && (kinds.GetArrayLength() != prompt.NumHiddenLayers ||
                kinds.EnumerateArray().Any(k => k.GetString() != "full_attention")))
            throw new NotSupportedException("The selected prompt encoder requires a different attention mask.");

        const string prefix = "text_encoder_2.encoder.block.0.layer.0.SelfAttention.";
        long buckets = weights[prefix + "relative_attention_bias.weight"].Dimensions[0];
        if (glyph.GetProperty("model_type").GetString() != "t5" ||
            glyph.GetProperty("d_model").GetInt32() != video.PoolWidth ||
            glyph.GetProperty("num_heads").GetInt32() != video.PoolHeads ||
            (long)glyph.GetProperty("d_kv").GetInt32() * video.PoolHeads != weights[prefix + "q.weight"].Dimensions[0] ||
            glyph.GetProperty("num_layers").GetInt32() != video.PoolLayers ||
            glyph.GetProperty("d_ff").GetInt32() != video.PoolExpansion ||
            glyph.GetProperty("vocab_size").GetInt32() != weights["text_encoder_2.shared.weight"].Dimensions[0] ||
            glyph.GetProperty("vocab_size").GetInt32() < 259 || glyph.GetProperty("eos_token_id").GetInt32() != 1 ||
            glyph.GetProperty("pad_token_id").GetInt32() != 0 || !glyph.GetProperty("is_gated_act").GetBoolean() ||
            glyph.GetProperty("feed_forward_proj").GetString() != "gated-gelu" ||
            glyph.GetProperty("relative_attention_num_buckets").GetInt32() != buckets ||
            glyph.GetProperty("relative_attention_max_distance").GetInt32() <= buckets / 4 ||
            !(glyph.GetProperty("layer_norm_epsilon").GetDouble() > 0) ||
            glyph.TryGetProperty("scalable_attention", out var scalable) && scalable.GetBoolean() ||
            transformer.ImageEmbedDim != weights["transformer.image_embedder.norm_in.weight"].Dimensions[0] ||
            !codec.UpsampleMatchChannel)
            throw new NotSupportedException("Invalid byte-level conditioning, image projection or decoder configuration.");
    }
}
