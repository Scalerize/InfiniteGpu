using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram VideoGrid(string root)
    {
        const string projection = "embeddings.patch_embeddings.proj";
        var kernel = Shape(root + projection + ".weight", 5);
        int width = (int)kernel[0], depth = (int)kernel[2], height = (int)kernel[3], patch = (int)kernel[4];
        int image = Number("crop_size", Number("image_size"));
        int frames = Number("frames_per_clip", Number("num_frames"));
        if (kernel[1] != 3 || image < height || image < patch || frames < depth ||
            Has(root + "embeddings.cls_token") || Has(root + "embeddings.position_embeddings"))
            throw new NotSupportedException(TensorProgram.Incomplete);
        var dimensions = ImageDimensions("patch_size", height, patch);
        if (dimensions != (height, patch)) throw new NotSupportedException(TensorProgram.Incomplete);
        Dimension("image_size", image);
        Dimension("num_frames", frames);
        Dimension("in_chans", 3);
        Dimension("tubelet_size", depth);
        Dimension("hidden_size", width);
        Attention("num_attention_heads", width);
        ImageBias(root + projection, width);
        string layers = root + "layer.";
        int count = Count(layers, ".attention.query.weight");
        int expansion = (int)Shape(layers + "0.mlp.fc1.weight", 2)[0];
        Dimension("num_hidden_layers", count);
        Dimension("intermediate_size", expansion);
        for (int i = 0; i < count; ++i)
        {
            string layer = layers + i + ".";
            ImageNorm(layer + "norm1", width);
            ImageNorm(layer + "norm2", width);
            foreach (string role in new[] { "query", "key", "value" })
            {
                string key = layer + "attention." + role;
                ImageLinear(key, width, width);
                bool bias = Has(key + ".bias");
                if (ImageOption("qkv_bias", bias) != bias) throw new NotSupportedException(TensorProgram.Incomplete);
            }
            ImageLinear(layer + "attention.proj", width, width);
            ImageLinear(layer + "mlp.fc1", expansion, width);
            ImageLinear(layer + "mlp.fc2", width, expansion);
        }
        ImageNorm(root + "layernorm", width);
        int classes = Has("classifier.weight") ? (int)Shape("classifier.weight", 2)[0] : 0;
        int pooling = 0, pooled = 0, query = 0;
        if (classes > 0)
        {
            const string self = "pooler.self_attention_layers.";
            if (!Shape("pooler.query_tokens", 3).AsSpan().SequenceEqual([1L, 1, width]))
                throw new NotSupportedException(TensorProgram.Incomplete);
            if (Has(self + "0.self_attn.q_proj.weight"))
            {
                pooling = Count(self, ".self_attn.q_proj.weight");
                Dimension("num_pooler_layers", pooling);
                for (int i = 0; i < pooling; ++i)
                {
                    int hidden = PoolProjection($"{self}{i}.", width, false);
                    if (i > 0 && pooled != hidden) throw new NotSupportedException(TensorProgram.Incomplete);
                    pooled = hidden;
                }
            }
            else if (Number("num_pooler_layers") != 0) throw new NotSupportedException(TensorProgram.Incomplete);
            query = PoolProjection("pooler.cross_attention_layer.", width, true);
            Dimension("num_labels", classes);
            ImageLinear("classifier", classes, width);
        }
        else if (Has("classifier.bias") || Has("pooler.query_tokens")) throw new NotSupportedException(TensorProgram.Incomplete);
        var clip = new PatchVideoGeometry(root, PatchVideoAttention.Tubelets, image, frames, depth, height, patch,
            width, expansion, Number("num_attention_heads"), count, classes) { Grid = new(pooling, pooled, query) };
        clip.Validate();
        Resolved["patch_size"] = patch;
        Resolved["patch_video"] = JsonSerializer.SerializeToNode(clip, PatchVideoGeometry.Options);
        return classes == 0 ? Model(VideoAttentionGrid.Implementation, "video-feature-extraction") :
            Model(VideoAttentionGrid.Implementation, "video-classification", "video-feature-extraction");
    }

    private int PoolProjection(string path, int width, bool cross)
    {
        ImageNorm(path + "layer_norm1", width);
        ImageNorm(path + "layer_norm2", width);
        int expansion = (int)Shape(path + "mlp.fc1.weight", 2)[0];
        ImageLinear(path + "mlp.fc1", expansion, width);
        ImageLinear(path + "mlp.fc2", width, expansion);
        string root = path + (cross ? "cross_attn." : "self_attn.");
        foreach (string role in new[] { "q_proj", "k_proj", "v_proj" }) ImageLinear(root + role, width, width);
        if (!cross) ImageLinear(root + "out_proj", width, width);
        else if (Has(root + "out_proj.weight")) throw new NotSupportedException(TensorProgram.Unknown);
        return expansion;
    }
}
