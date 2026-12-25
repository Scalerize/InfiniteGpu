using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

internal static partial class ImageWeights
{
    // Packed query, key and value are adjacent on disk. Keep their exact file ranges
    // so a selected layer can be staged without reading any neighbouring weights.
    private static void Attention(WeightSlice tensor, string key, HashSet<string> source, bool window,
        Action<WeightSlice> add)
    {
        bool twin = source.Contains("head_dist.weight");
        string[] fields = key.Split('.');
        if (fields.Length > 1 && fields[^1] is not ("weight" or "bias") &&
            (!window || fields[^1] is not ("q_bias" or "v_bias" or "logit_scale" or "relative_coords_table"
                or "relative_position_bias_table" or "relative_position_index" or "attn_mask"))) throw Invalid();
        string? stem = fields switch
        {
            ["patch_embed", "proj", var parameter] => "embeddings.patch_embeddings.projection." + parameter,
            ["patch_embed", "norm", var parameter] when window => "embeddings.norm." + parameter,
            ["cls_token"] when !window => "embeddings.cls_token",
            ["dist_token"] when !window => "embeddings.distillation_token",
            ["pos_embed"] when !window => "embeddings.position_embeddings",
            ["absolute_pos_embed"] when window => "embeddings.position_embeddings",
            ["norm", var parameter] => "layernorm." + parameter,
            ["head", "fc", var parameter] when window => "classifier." + parameter,
            ["head", var parameter] => (twin ? "cls_classifier." : "classifier.") + parameter,
            ["head_dist", var parameter] when !window => "distillation_classifier." + parameter,
            _ => null
        };
        if (stem != null)
        {
            add(tensor with { Name = stem });
            return;
        }
        if (window && fields is ["layers", var group, "downsample", "norm" or "reduction", "weight" or "bias"])
        {
            // Some archives attach a merge to the next stage instead of the previous one.
            int index = Index(group) - (source.Contains("layers.0.downsample.reduction.weight") ? 0 : 1);
            if (index < 0) throw Invalid();
            add(tensor with { Name = $"encoder.layers.{index}.downsample.{fields[3]}.{fields[4]}" });
            return;
        }

        string layer;
        ReadOnlySpan<string> role;
        if (window && fields is ["layers", var level, "blocks", var block, ..])
        {
            layer = $"encoder.layers.{Index(level)}.blocks.{Index(block)}.";
            role = fields.AsSpan(4);
            // These are derived from the runtime grid in WindowEncoder.
            if (role is ["attn_mask"] or ["attn", "relative_position_index" or "relative_coords_table"]) return;
        }
        else if (!window && fields is ["blocks", var blockIndex, ..])
        {
            layer = $"encoder.layer.{Index(blockIndex)}.";
            role = fields.AsSpan(2);
        }
        else throw Invalid();

        string attention = layer + (window ? "attention.self." : "attention.attention.");
        if (role is ["attn", "qkv", "weight" or "bias"])
        {
            SplitAttention(tensor, attention, fields[^1], add);
            return;
        }
        if (window && role is ["attn", "q_bias" or "v_bias"])
        {
            string root = key[..^"q_bias".Length];
            if (!source.Contains(root + "q_bias") || !source.Contains(root + "v_bias") ||
                !source.Contains(root + "logit_scale")) throw Invalid();
            add(tensor with { Name = attention + (role[1] == "q_bias" ? "query.bias" : "value.bias") });
            return;
        }
        string name = role switch
        {
            ["norm1", var p] => layer + "layernorm_before." + p,
            ["norm2", var p] => layer + "layernorm_after." + p,
            ["attn", "proj", var p] => layer + "attention.output.dense." + p,
            ["mlp", "fc1", var p] => layer + "intermediate.dense." + p,
            ["mlp", "fc2", var p] => layer + "output.dense." + p,
            ["attn", "relative_position_bias_table"] when window => attention + "relative_position_bias_table",
            ["attn", "logit_scale"] when window => attention + "logit_scale",
            ["attn", "cpb_mlp", "0" or "2", "weight" or "bias"] when window =>
                attention + "continuous_position_bias_mlp." + role[2] + "." + role[3],
            _ => throw Invalid()
        };
        add(tensor with { Name = name });
    }

    private static void SplitAttention(WeightSlice source, string attention, string parameter, Action<WeightSlice> add)
    {
        long[] shape = source.Dimensions;
        if (source.SourceLayout != null || source.Ggml != null || shape.Length != (parameter == "weight" ? 2 : 1) ||
            shape[0] <= 0 || shape[0] % 3 != 0 || shape.Length == 2 && shape[0] / 3 != shape[1] ||
            source.Length != TensorSource.ByteLength(source.DType, shape))
            throw Invalid();
        long bytes = source.Length / 3;
        for (int i = 0; i < 3; ++i)
        {
            string role = i switch { 0 => "query", 1 => "key", _ => "value" };
            long offset = checked(source.Offset + i * bytes);
            add(source with
            {
                Name = attention + role + "." + parameter,
                Dimensions = shape.Length == 1 ? [shape[0] / 3] : [shape[1], shape[1]],
                Offset = offset, Length = bytes,
                PreviousPayloadEnd = i == 0 ? source.PreviousPayloadEnd : offset
            });
        }
    }
}
