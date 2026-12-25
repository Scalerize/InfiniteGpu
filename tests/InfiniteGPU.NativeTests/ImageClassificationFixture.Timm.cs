using System.Text.Json;

internal sealed partial class ImageClassificationFixture
{
    internal void PackedImage(string path, bool windows, bool distilled, bool continuous = false)
    {
        const string prefix = "timm_model.";
        Add(prefix + "patch_embed.proj.weight", 8, 3, 2, 2);
        Add(prefix + "patch_embed.proj.bias", 8);
        if (windows) Norm(prefix + "patch_embed.norm", 8);
        else
        {
            Add(prefix + "cls_token", 1, 1, 8);
            Add(prefix + "pos_embed", 1, distilled ? 37 : 36, 8);
            if (distilled) Add(prefix + "dist_token", 1, 1, 8);
        }
        for (int group = 0; group < 2; ++group)
        {
            int width = windows ? 8 << group : 8;
            string root = windows ? $"{prefix}layers.{group}.blocks.0." : $"{prefix}blocks.{group}.";
            if (continuous)
            {
                Add(root + "attn.qkv.weight", 3 * width, width);
                Add(root + "attn.q_bias", width);
                Add(root + "attn.v_bias", width);
                Add(root + "attn.logit_scale", 2, 1, 1);
                Linear(root + "attn.cpb_mlp.0", 11, 2);
                Add(root + "attn.cpb_mlp.2.weight", 2, 11);
                Add(root + "attn.relative_coords_table", 1, 5, 5, 2);
            }
            else Linear(root + "attn.qkv", 3 * width, width);
            Linear(root + "attn.proj", width, width);
            Norm(root + "norm1", width);
            Norm(root + "norm2", width);
            Linear(root + "mlp.fc1", 3 * width + 1, width);
            Linear(root + "mlp.fc2", width, 3 * width + 1);
            if (windows && !continuous)
            {
                Add(root + "attn.relative_position_bias_table", 25, 2);
                Add(root + "attn.relative_position_index", 9, 9);
            }
        }
        if (windows)
        {
            Norm(prefix + "layers.1.downsample.norm", continuous ? 16 : 32);
            Add(prefix + "layers.1.downsample.reduction.weight", 16, 32);
        }
        Norm(prefix + "norm", windows ? 16 : 8);
        Linear(prefix + (windows ? "head.fc" : "head"), 3, windows ? 16 : 8);
        if (distilled) Linear(prefix + "head_dist", 3, 8);
        var config = new
        {
            architecture = continuous ? "custom_window4to3_8to10" : "custom",
            num_classes = 3, global_pool = windows ? "avg" : "token",
            model_args = new { num_heads = 2, head_dim = 4 },
            pretrained_cfg = new
            {
                input_size = new[] { 3, 10, 14 }, interpolation = "bilinear",
                mean = new[] { .45, .5, .55 }, std = new[] { .3, .2, .4 }, crop_pct = .8
            }
        };
        Save(path, JsonSerializer.Serialize(config));
    }
}
