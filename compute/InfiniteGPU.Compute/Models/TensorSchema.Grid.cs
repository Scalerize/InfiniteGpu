using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    // Match operators and declared roles, even when the checkpoint was exported under a different model name.
    private CheckpointBinding? BindGrid(DecoderConfig decoder)
    {
        if (decoder.Axes == null || !_config.TryGetProperty("vision_config", out var vision) ||
            vision.ValueKind != JsonValueKind.Object || Prefix("patch_embed.proj.weight") is not { } root ||
            !Has(root + "pos_embed.weight") || !Has(root + "merger.linear_fc1.weight") ||
            !Has(root + "merger.linear_fc2.weight") ||
            vision.TryGetProperty("deepstack_visual_indexes", out var extra) &&
                extra.ValueKind != JsonValueKind.Null && (extra.ValueKind != JsonValueKind.Array || extra.GetArrayLength() > 0) ||
            vision.TryGetProperty("window_size", out var windows) && windows.ValueKind is not JsonValueKind.Null)
            return null;

        var config = Component("vision_config");
        var kernel = Shape(root + "patch_embed.proj.weight", 5);
        int width = (int)kernel[0], channels = config.Number("in_channels", 3);
        int patch = config.Number("patch_size"), temporal = config.Number("temporal_patch_size", 1);
        int merge = config.Number("spatial_merge_size");
        bool channelsLast = kernel.AsSpan(1).SequenceEqual([(long)temporal, patch, patch, channels]);
        if (!channelsLast && !kernel.AsSpan(1).SequenceEqual([(long)channels, temporal, patch, patch]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        int depth = Count(root + "blocks.", ".attn.qkv.weight");
        int expansion = (int)Shape(root + "blocks.0.mlp.linear_fc1.weight", 2)[0];
        var positions = Shape(root + "pos_embed.weight", 2);
        int side = SquareRoot(positions[0]);
        if (positions[1] != width) throw new NotSupportedException(TensorProgram.Incomplete);
        config.Dimension("hidden_size", width);
        config.Dimension("depth", depth);
        config.Dimension("intermediate_size", expansion);
        config.Dimension("num_position_embeddings", positions[0]);
        config.Dimension("out_hidden_size", decoder.HiddenSize);
        Vector(root + "patch_embed.proj.bias", width);
        for (int i = 0; i < depth; ++i)
        {
            string layer = FormattableString.Invariant($"{root}blocks.{i}.");
            Norm(layer + "norm1");
            Norm(layer + "norm2");
            Projection(layer + "attn.qkv", checked(3 * width), width);
            Projection(layer + "attn.proj", width, width);
            Projection(layer + "mlp.linear_fc1", expansion, width);
            Projection(layer + "mlp.linear_fc2", width, expansion);
        }
        int merged = checked(merge * merge * width);
        Norm(root + "merger.norm");
        Projection(root + "merger.linear_fc1", merged, merged);
        Projection(root + "merger.linear_fc2", decoder.HiddenSize, merged);

        var rope = vision.TryGetProperty("rope_parameters", out var settings) && settings.ValueKind == JsonValueKind.Object
            ? settings : vision;
        if (rope.TryGetProperty("rope_type", out var type) && type.GetString() != "axial")
            return null;
        var grid = new GridPrompt(root, decoder.Shape.LayerRoot, decoder.Shape.HeadName, depth, width,
            expansion, config.Number("num_heads"), side, patch, temporal, merge, channels, channelsLast,
            rope.TryGetProperty("rope_theta", out var theta) ? theta.GetDouble() : 10000,
            vision.TryGetProperty("layer_norm_eps", out var eps) ? eps.GetDouble() : 1e-6,
            vision.TryGetProperty("hidden_act", out var act) ? act.GetString()! : "gelu_pytorch_tanh",
            decoder.HiddenSize, decoder.MaxPositionEmbeddings, Token("image_token_id"),
            Number("video_token_id", -1) < 0 ? null : Token("video_token_id"),
            Token("vision_start_token_id"), Token("vision_end_token_id"));
        var network = grid.Network();
        Resolved["model_type"] = GridPrompt.Implementation;
        Resolved["grid_prompt"] = JsonSerializer.SerializeToNode(grid, HybridModel.Options);
        Resolved["text_config"] = JsonSerializer.SerializeToNode(decoder, HybridModel.Options);
        string[] tasks = grid.VideoToken.HasValue ? ["text-generation", "image-text-to-text", "video-text-to-text"]
            : ["text-generation", "image-text-to-text"];
        return new(new(GridPrompt.Implementation, tasks), network, JsonSerializer.SerializeToUtf8Bytes(Resolved))
            { Decoder = decoder };

        int Token(string name)
        {
            int id = Number(name, -1);
            return (uint)id < (uint)decoder.VocabSize ? id : throw new NotSupportedException(TensorProgram.Incomplete);
        }

        void Norm(string name)
        {
            Vector(name + ".weight", width);
            Vector(name + ".bias", width);
        }

        void Projection(string name, int rows, int columns)
        {
            Matrix(name + ".weight", rows, columns);
            Vector(name + ".bias", rows);
        }
    }
}
