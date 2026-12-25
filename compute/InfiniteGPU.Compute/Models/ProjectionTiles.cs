namespace InfiniteGPU.Compute.Models;

/// <summary>Storage shared by the planner and the offline worker. Only matrices consumed via
/// Linear, Lookup, CopyRows or AddPositions may leave the resident set. Direct indexing, normalization, convolution and
/// arbitrary tensor views retain their full allocation, even if a particular tensor has rank two.</summary>
public static class ProjectionTiles
{
    // A full streaming decision also applies to the recurrent decoder of a compound stage.
    public const long All = 1;

    public static long ResidentBytes(WeightSlice tensor)
    {
        if (tensor.DType is not ("F32" or "F16" or "BF16") ||
            tensor.Dimensions is not [> 0 and <= int.MaxValue, > 0 and <= int.MaxValue / sizeof(float)])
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
        return rows ? checked(tensor.Dimensions[0] * tensor.Dimensions[1] * sizeof(float)) : 0;
    }
}
