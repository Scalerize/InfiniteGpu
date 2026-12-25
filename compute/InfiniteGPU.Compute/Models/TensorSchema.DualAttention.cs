using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram? DualAttention()
    {
        const string key = "vision_tower.blocks.0.0.spatial_block.window_attn.";
        string? prefix = Prefix(key + "fn.qkv.weight");
        bool nested = prefix != null;
        prefix ??= Prefix(key + "qkv.weight");
        if (prefix == null) return null;
        if (!_config.TryGetProperty("vision_config", out var image) || !_config.TryGetProperty("text_config", out var text))
            throw new NotSupportedException("The image and language encoders need vision_config and text_config.");
        var vision = new TensorSchema(image, _tensors.Values);
        var layers = vision.DualAttentionLayers(prefix + "vision_tower.", nested);
        var sequence = new TensorSchema(text, _tensors.Values);
        var language = sequence.DualAttentionLanguage();
        int channels = layers[^1].Channels;
        string? projector = Prefix("image_projection.weight");
        bool linear = projector != null;
        if (linear) Matrix(projector + "image_projection.weight", language.Width, channels);
        else
        {
            projector = Prefix("image_projection") ?? throw new NotSupportedException(TensorProgram.Incomplete);
            Matrix(projector + "image_projection", channels, language.Width);
        }
        // The projector is built from vision_config. Legacy exports may retain an unrelated
        // top-level default even when the checkpoint and embedded language model agree.
        if (image.TryGetProperty("projection_dim", out _)) vision.Dimension("projection_dim", language.Width);
        else Dimension("projection_dim", language.Width);
        ImageNorm(projector + "image_proj_norm", language.Width);
        string position = projector + (linear ? "image_position_embed." : "image_pos_embed.");
        var columns = Shape(position + "column_embeddings.weight", 2);
        var rows = Shape(position + "row_embeddings.weight", 2);
        if (rows[1] + columns[1] != channels) throw new NotSupportedException(TensorProgram.Incomplete);
        string time = projector + "visual_temporal_embed.pos_idx_to_embed";
        if (Has(time)) Matrix(time, Shape(time, 2)[0], channels);
        else if (!linear && (!image.TryGetProperty("visual_temporal_embedding", out var temporal) ||
            !temporal.TryGetProperty("type", out var type) || type.GetString() != "COSINE"))
            throw new NotSupportedException("The projection needs its temporal embeddings.");
        string[] sources = image.TryGetProperty("image_feature_source", out var source)
            ? source.Deserialize<string[]>() ?? throw new NotSupportedException(TensorProgram.Incomplete)
            : ["spatial_avg_pool", "temporal_avg_pool"];
        string activation = image.TryGetProperty("activation_function", out var act) ? act.GetString()! : "gelu";
        var geometry = new DualAttentionGeometry(layers, vision.Number("window_size"), activation, projector!,
            linear, (int)rows[0], (int)columns[0], sources, language);
        Resolved[DualAttentionGeometry.Implementation] = JsonSerializer.SerializeToNode(geometry, DualAttentionGeometry.Options);
        Resolved["text_config"] = sequence.Resolved;
        return Model(DualAttentionGeometry.Implementation, "image-text-to-text", "image-to-text");
    }

    private DualAttentionLayer[] DualAttentionLayers(string root, bool nested)
    {
        string suffix = nested ? ".proj.weight" : ".conv.weight";
        int levels = Count(root + "convs.", suffix);
        int[] strides = LevelParameters("patch_stride", levels);
        int[] heads = LevelParameters("num_heads", levels);
        int[] groups = LevelParameters("num_groups", levels);
        if (!_config.TryGetProperty("patch_padding", out var pads) || pads.ValueKind != JsonValueKind.Array ||
            pads.GetArrayLength() != levels || !_config.TryGetProperty("patch_prenorm", out var pre) ||
            pre.ValueKind != JsonValueKind.Array || pre.GetArrayLength() != levels)
            throw new NotSupportedException(TensorProgram.Incomplete);
        int[] kernels = new int[levels], widths = new int[levels], depths = new int[levels];
        List<DualAttentionLayer> result = [];
        int input = 3;
        for (int i = 0; i < levels; ++i)
        {
            string conv = $"{root}convs.{i}";
            var shape = Shape(conv + suffix, 4);
            int width = widths[i] = (int)shape[0];
            int kernel = kernels[i] = (int)shape[2];
            bool norm = pre[i].GetBoolean();
            var reduction = new DualAttentionLayer(conv + ".", width, kernel, strides[i], pads[i].GetInt32(),
                1, 0, false, nested, norm);
            Kernel(conv + suffix, width, input, kernel, kernel);
            ImageBias(reduction.Projection, width);
            ImageNorm(conv + ".norm", norm ? input : width);
            result.Add(reduction);
            input = width;
            string group = $"{root}blocks.{i}.";
            depths[i] = Count(group, nested ? ".spatial_block.window_attn.fn.qkv.weight" : ".spatial_block.window_attn.qkv.weight");
            for (int j = 0; j < depths[i]; ++j)
            {
                result.Add(DualAttentionBranch($"{group}{j}.spatial_block.", width, heads[i], false, nested));
                result.Add(DualAttentionBranch($"{group}{j}.channel_block.", width, groups[i], true, nested));
            }
        }
        Dimensions("patch_size", kernels);
        Dimensions(_config.TryGetProperty("embed_dim", out _) ? "embed_dim" : "dim_embed", widths);
        Dimensions("depths", depths);
        return result.ToArray();
    }

    private DualAttentionLayer DualAttentionBranch(string prefix, int channels, int groups, bool channel, bool nested)
    {
        var layer = new DualAttentionLayer(prefix, channels, 1, 0, 0, groups, 0, channel, nested, false);
        int kernel = (int)Shape(layer.Convolution(1) + ".weight", 4)[2];
        for (int k = 1; k <= 2; k++)
        {
            string name = layer.Convolution(k);
            Kernel(name + ".weight", channels, 1, kernel, kernel);
            ImageBias(name, channels);
        }
        ImageNorm(layer.AttentionNorm, channels);
        ImageLinear(layer.AttentionPath + "qkv", checked(3 * channels), channels);
        ImageLinear(layer.AttentionPath + "proj", channels, channels);
        ImageNorm(layer.FeedForwardNorm, channels);
        int expansion = (int)Shape(layer.FeedForward + "fc1.weight", 2)[0];
        ImageLinear(layer.FeedForward + "fc1", expansion, channels);
        ImageLinear(layer.FeedForward + "fc2", channels, expansion);
        return layer with { Kernel = kernel, Padding = kernel / 2, Expansion = expansion };
    }

    private DualAttentionText DualAttentionLanguage()
    {
        string root = Prefix("encoder.layers.0.self_attn.q_proj.weight") ?? throw new NotSupportedException(TensorProgram.Incomplete);
        var table = Shape(root + "encoder.embed_positions.weight", 2);
        int positions = Number("max_position_embeddings");
        if (positions < 1 || positions > table[0]) throw new NotSupportedException(TensorProgram.Incomplete);
        int width = (int)table[1];
        Matrix(root + "decoder.embed_positions.weight", table[0], width);
        bool shared = Has(root + "shared.weight");
        string vocabulary = root + (shared ? "shared.weight" : "encoder.embed_tokens.weight");
        int rows = (int)Shape(vocabulary, 2)[0];
        Matrix(vocabulary, rows, width);
        Dimension("d_model", width);
        Dimension("vocab_size", rows);
        if (Has(root + "encoder.embed_tokens.weight")) Matrix(root + "encoder.embed_tokens.weight", rows, width);
        if (!shared || Has(root + "decoder.embed_tokens.weight")) Matrix(root + "decoder.embed_tokens.weight", rows, width);
        SequenceStack(root + "encoder.", "encoder", width, false);
        SequenceStack(root + "decoder.", "decoder", width, true);
        string output = Prefix("final_logits_bias") ?? Prefix("lm_head.weight") ?? "";
        if (Has(output + "final_logits_bias")) Matrix(output + "final_logits_bias", 1, rows);
        if (Has(output + "lm_head.weight")) Matrix(output + "lm_head.weight", rows, width);
        if ((uint)Number("decoder_start_token_id", -1) >= (uint)rows || (uint)Number("eos_token_id", -1) >= (uint)rows ||
            (uint)Number("forced_bos_token_id") >= (uint)rows)
            throw new NotSupportedException(TensorProgram.Incomplete);
        bool pre = _config.TryGetProperty("normalize_before", out var normalize) ? normalize.GetBoolean() :
            Has(root + "encoder.layer_norm.weight") && Has(root + "decoder.layer_norm.weight");
        Resolved["model_type"] = "bart";
        int Read(string name) => Resolved[name]!.GetValue<int>();
        return new(root, output, width, positions, rows, Read("encoder_layers"), Read("decoder_layers"),
            Read("encoder_attention_heads"), Read("decoder_attention_heads"), Read("encoder_ffn_dim"),
            Read("decoder_ffn_dim"), checked((int)table[0] - positions), pre, shared && !Has(root + "decoder.embed_tokens.weight"));
    }
}
