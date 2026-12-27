namespace InfiniteGPU.Compute.Models;

/// <summary>Storage shared by the planner and the offline worker. Only matrices consumed via
/// Linear, Lookup, CopyRows, AddPositions or an explicitly supported filter may leave the resident set.
/// Direct indexing, normalization and arbitrary tensor views retain their full allocation.</summary>
public static partial class ProjectionTiles
{
    // A full streaming decision also applies to the recurrent decoder of a compound stage.
    public const long All = 1;

    public static long ResidentBytes(WeightSlice tensor, bool extended = true)
    {
        long bytes = ResidentBytes(tensor, out bool newer);
        return extended || !newer ? bytes : 0;
    }

    internal static long ResidentBytes(WeightSlice tensor, out bool newer)
    {
        newer = false;
        if (tensor.DType is not ("F32" or "F16" or "BF16")) return 0;
        if (tensor.Dimensions.Length is 4 or 5 && Filter(tensor.Name))
        {
            newer = true;
            return FilterBytes(tensor);
        }
        if (tensor.Dimensions is not [> 0 and <= int.MaxValue, > 0 and <= int.MaxValue / sizeof(float)])
            return 0;

        if (tensor.Name.EndsWith(".pos_mtx", StringComparison.Ordinal) ||
            tensor.Name.EndsWith(".cond_pos_mtx", StringComparison.Ordinal))
            return checked(tensor.Dimensions[0] * tensor.Dimensions[1] * sizeof(float));
        if (!tensor.Name.EndsWith(".weight", StringComparison.Ordinal)) return 0;
        ReadOnlySpan<char> path = tensor.Name.AsSpan()[..^7];
        bool rows = path[(path.LastIndexOf('.') + 1)..] switch
        {
            "embed_tokens" or "token_embedding" or "word_embeddings" or "codebook_embedding" or "shared" or
                "lm_head" or "vocab_projector" or "decoder" or "proj_out" => true,
            "embed_positions" or "position_embeddings" or "distance_embedding" or
                "x_position_embeddings" or "y_position_embeddings" or
                "h_position_embeddings" or "w_position_embeddings" => true,
            // Text towers address a contiguous range. A spatial tower with the same leaf
            // name may interpolate the full two-dimensional grid.
            "position_embedding" => path is "text_model.embeddings.position_embedding" ||
                path.EndsWith(".text_model.embeddings.position_embedding", StringComparison.Ordinal),
            "embedding" => path.Contains(".depth_embeddings.", StringComparison.Ordinal),
            "patch_embedding" => path.EndsWith(".patch_embedder.patch_embedding", StringComparison.Ordinal),
            "vision_projection" => true,
            "text_proj" => path is "transformer.patch_embed.text_proj",
            "q" or "k" or "v" or "o" or "query" or "key" or "value" or "qkv" or
                "q_proj" or "k_proj" or "v_proj" or "o_proj" or "in_proj" or "out_proj" or "z_proj" or "relative_k_proj" or
                "q_lin" or "k_lin" or "v_lin" or "out_lin" or "to_q" or "to_k" or "to_v" or "proj_attn" => true,
            "fc1" or "fc2" or "dense" or "wi" or "wi_0" or "wi_1" or "wo" or "w12" or "w1" or "w2" or "w3" or
                "lin1" or "lin2" or "linear" or "linear1" or "linear2" or "linear_1" or "linear_2" or
                "gate_proj" or "up_proj" or "down_proj" or "linear_q" or "linear_kv" or "linear_qkv" or
                "linear_out" or "visual_projection" or "text_projection" or "embeddings_project" or "depth_linear" or
                "input_linear" or "point_linear" or "kv_linear" or "init_query_linear" => true,
            "weights_in" or "weights_out" => path.Contains(".mlp.", StringComparison.Ordinal),
            "time_proj" => path.EndsWith(".condition_embedder.time_proj", StringComparison.Ordinal),
            "pwconv1" or "pwconv2" or "pointwise_conv1" or "pointwise_conv2" =>
                path.Contains(".layers.", StringComparison.Ordinal),
            _ => path is "classifier" or "pre_classifier" or "class_labels_classifier" or "mobile.head.classifier" or
                "cls_classifier" or "distillation_classifier" or "classifier.0" or "classifier.1" or "classifier.3" ||
                path.EndsWith(".downsample.reduction", StringComparison.Ordinal) &&
                    path.Contains("encoder.layers.", StringComparison.Ordinal) ||
                path.EndsWith(".attention.proj", StringComparison.Ordinal) &&
                    (path.StartsWith("layer.", StringComparison.Ordinal) || path.Contains(".layer.", StringComparison.Ordinal)) ||
                path.EndsWith(".modality_projection.proj", StringComparison.Ordinal) ||
                path.StartsWith("model.vision_tower.layers.", StringComparison.Ordinal) &&
                path.EndsWith(".attn.proj", StringComparison.Ordinal) ||
                path.EndsWith(".to_out.0", StringComparison.Ordinal) ||
                path.EndsWith(".mlp.0", StringComparison.Ordinal) ||
                path.EndsWith(".mlp.2", StringComparison.Ordinal) ||
                path.EndsWith(".net.0.proj", StringComparison.Ordinal) ||
                path.EndsWith(".net.2", StringComparison.Ordinal)
        };
        newer = !rows && Additional(path);
        return rows || newer ? checked(tensor.Dimensions[0] * tensor.Dimensions[1] * sizeof(float)) : 0;
    }

    // Restrict these names to the paths that call Linear. Other encoders (for
    // instance Zipformer) can use a view of a similarly named position matrix.
    private static bool Additional(ReadOnlySpan<char> path)
    {
        if (path is "transformer.context_embedder.1" || path.StartsWith("transformer.adapter.", StringComparison.Ordinal) ||
            path.StartsWith("transformer_2.adapter.", StringComparison.Ordinal) ||
            path is "vae.decoder.feature_expand" or "vae.decoder.first_frame_proj_out" ||
            (path.StartsWith("transformer.", StringComparison.Ordinal) ||
             path.StartsWith("vae.decoder.transformer_blocks.", StringComparison.Ordinal)) &&
                path.EndsWith(".attn.qkv_proj", StringComparison.Ordinal) ||
            path.StartsWith("transformer.transformer_blocks.", StringComparison.Ordinal) &&
            path[(path.LastIndexOf('.') + 1)..] is "add_q_proj" or "add_k_proj" or "add_v_proj" or "to_add_out" or "to_gate_compress" ||
            path.StartsWith("text_encoder.layers.", StringComparison.Ordinal) &&
            path.Contains(".linear_attn.", StringComparison.Ordinal) &&
            path[(path.LastIndexOf('.') + 1)..] is "in_proj_qkv" or "in_proj_z" or "in_proj_a" or "in_proj_b")
            return true;
        // The two audio/video streams use bias-free and gated projections.
        // Norms and modulation tables never match this two-dimensional .weight path.
        if (path.StartsWith("connectors.", StringComparison.Ordinal) ||
            path.StartsWith("transformer.world.", StringComparison.Ordinal) ||
            path.StartsWith("transformer.av_cross_attn_", StringComparison.Ordinal) ||
            path.StartsWith("transformer.audio_", StringComparison.Ordinal) ||
            path.StartsWith("transformer.prompt_adaln.", StringComparison.Ordinal) ||
            path.StartsWith("transformer.time_embed.", StringComparison.Ordinal) ||
            path is "transformer.proj_in" or "transformer.vjepa_patchify_proj" or "transformer.context_embedder" or
                "vae.decoder.proj_in" ||
            path.StartsWith("transformer.transformer_blocks.", StringComparison.Ordinal) &&
                path.EndsWith(".to_gate_logits", StringComparison.Ordinal) ||
            path.StartsWith("transformer.audio.", StringComparison.Ordinal) ||
            path.StartsWith("transformer.video.", StringComparison.Ordinal)) return true;
        int last = path.LastIndexOf('.');
        if (last < 0) return path is "encoder_projector" or "projector" or "qa_outputs" or "image_projection";
        var root = path[..last];
        var role = path[(last + 1)..];
        if (root is "class_labels_classifier.layers" or "bbox_predictor.layers")
            return !role.IsEmpty && !role.ContainsAnyExceptInRange('0', '9');
        return role switch
        {
            "linear_fc1" or "linear_fc2" => root.EndsWith(".merger", StringComparison.Ordinal) ||
                root.EndsWith(".mlp", StringComparison.Ordinal) && root.Contains(".blocks.", StringComparison.Ordinal),
            "proj" => root.EndsWith(".merger", StringComparison.Ordinal) ||
                root.StartsWith("prompts_generator.decoder.", StringComparison.Ordinal) &&
                root.EndsWith(".cross_attn", StringComparison.Ordinal) ||
                root.EndsWith(".attn", StringComparison.Ordinal) && root.Contains(".blocks.", StringComparison.Ordinal),
            "intermediate_dense" or "output_dense" => root.EndsWith(".feed_forward", StringComparison.Ordinal) ||
                root.EndsWith(".ffn1", StringComparison.Ordinal) || root.EndsWith(".ffn2", StringComparison.Ordinal),
            "linear_k" or "linear_v" or "linear_pos" => root.Contains("encoder.layers.", StringComparison.Ordinal)
                && root.EndsWith(".self_attn", StringComparison.Ordinal),
            "qkp_in_proj" or "vg_in_proj" => root.EndsWith(".self_attn", StringComparison.Ordinal),
            "gru_rel_pos_linear" => root.EndsWith(".attention", StringComparison.Ordinal),
            "message_fc" => root.StartsWith("vision_model.encoder.layers.", StringComparison.Ordinal),
            "0" or "2" => root.EndsWith(".continuous_position_bias_mlp", StringComparison.Ordinal),
            "3" => root.EndsWith(".mlp", StringComparison.Ordinal) &&
                root.StartsWith("prompts_generator.", StringComparison.Ordinal),
            "proj_in" => root is "backbone" or "transformer.context_embedder" or "transformer.auxiliary" ||
                root.StartsWith("unet.", StringComparison.Ordinal),
            "add_q_proj" or "add_k_proj" or "add_v_proj" or "to_add_out" =>
                root.StartsWith("transformer.transformer_blocks.", StringComparison.Ordinal) &&
                root.EndsWith(".attn", StringComparison.Ordinal),
            "proj_mlp" => root.StartsWith("transformer.single_transformer_blocks.", StringComparison.Ordinal),
            "time_emb_proj" => root.StartsWith("unet.", StringComparison.Ordinal),
            "projection" => root.EndsWith("feature_projection", StringComparison.Ordinal) ||
                root.Contains("encoder.layers.", StringComparison.Ordinal) &&
                (root.EndsWith(".self_attn", StringComparison.Ordinal) || root.EndsWith(".message_attn", StringComparison.Ordinal)),
            "patchifier" => root is "vision_tower" || root.EndsWith(".vision_tower", StringComparison.Ordinal),
            "image_projection" => true,
            "from_quantizer" => root is "audio_tokenizer",
            "project_out" => root is "audio_tokenizer.quantizer",
            "lin" => root is "audio_tokenizer.decoder",
            "out" => root is "encoder_embed",
            "decoder_projector" or "conv2_in" or "conv2_out" or "lstm_proj" => root is "decoder",
            "encoder_proj" or "decoder_proj" or "duration_linear" or "output_linear" => root is "joiner",
            "head" => root is "joint" or "text_model",
            _ => false
        };
    }

    // The diffusion loader supplies canonical component-qualified names. Its
    // 2D and 3D kernels are dense and contiguous on the output-channel axis.
    private static bool Filter(string name)
    {
        if (name is "transformer.patch_embedding.weight" or "transformer_2.patch_embedding.weight" or
            "transformer.patch_embed.proj.weight" or "transformer.x_embedder.proj.weight" or "transformer.x_embedder.weight" or
            "transformer.auxiliary.patch_embedding.weight" or "transformer.video.x_embedder.proj.weight") return true;
        if (!name.EndsWith(".weight", StringComparison.Ordinal) ||
            !(name.StartsWith("unet.", StringComparison.Ordinal) || name.StartsWith("vae.", StringComparison.Ordinal)))
            return false;
        var path = name.AsSpan()[..^7];
        return path[(path.LastIndexOf('.') + 1)..] is "conv" or "conv1" or "conv2" or "conv_shortcut" or "conv_in"
            or "conv_out" or "time_conv" or "time_conv_out" or "quant_conv" or "post_quant_conv" or "proj_in"
            or "proj_out" or "to_qkv" or "proj" || path.EndsWith(".resample.1", StringComparison.Ordinal);
    }
}
