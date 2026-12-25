using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram Tubelets(string root)
    {
        long[] kernel = Shape(root + "embeddings.patch_embeddings.projection.weight", 5);
        long width = kernel[0];
        if (kernel[1] != 3 || kernel[3] != kernel[4] || Number("num_frames", 16) < kernel[2] ||
            Number("image_size", 224) < kernel[3] || Has(root + "embeddings.cls_token") ||
            Has(root + "embeddings.position_embeddings"))
            throw new NotSupportedException(TensorProgram.Unknown);
        Dimension("hidden_size", width);
        Dimension("num_channels", 3);
        Dimension("tubelet_size", kernel[2]);
        Dimension("patch_size", kernel[3]);
        ImageBias(root + "embeddings.patch_embeddings.projection", (int)width);
        Attention("num_attention_heads", width);
        string prefix = root + "encoder.layer.";
        int layers = Count(prefix, ".attention.attention.query.weight");
        Dimension("num_hidden_layers", layers);
        long expansion = Shape(prefix + "0.intermediate.dense.weight", 2)[0];
        Dimension("intermediate_size", expansion);
        for (int i = 0; i < layers; ++i)
        {
            string layer = prefix + i;
            string attention = layer + ".attention.attention.";
            BindPatchLayer(layer + ".", (int)width, (int)expansion);
            if (Has(attention + "q_bias") || Has(attention + "v_bias"))
            {
                if (Has(attention + "query.bias") || Has(attention + "value.bias"))
                    throw new NotSupportedException(TensorProgram.Incomplete);
                Vector(attention + "q_bias", width);
                Vector(attention + "v_bias", width);
            }
        }
        bool normalized = Has(root + "layernorm.weight");
        if (normalized) ImageNorm(root + "layernorm", (int)width);
        int classes = Has("classifier.weight") ? (int)Shape("classifier.weight", 2)[0] : 0;
        if (classes > 0)
        {
            bool mean = Has("fc_norm.weight");
            if (mean == normalized) throw new NotSupportedException(TensorProgram.Incomplete);
            if (mean) ImageNorm("fc_norm", (int)width);
            ImageLinear("classifier", classes, (int)width);
        }
        else if (Has("classifier.bias")) throw new NotSupportedException(TensorProgram.Incomplete);
        var geometry = new PatchVideoGeometry(root, PatchVideoAttention.Tubelets, Number("image_size", 224),
            Number("num_frames", 16), (int)kernel[2], (int)kernel[3], (int)kernel[4], (int)width, (int)expansion,
            Number("num_attention_heads"), layers, classes, Sinusoidal: true) { NoOutputNorm = !normalized };
        geometry.Validate();
        Resolved["patch_video"] = JsonSerializer.SerializeToNode(geometry, PatchVideoGeometry.Options);
        return classes == 0 ? Model("videomae", "video-feature-extraction") :
            Model("videomae", "video-classification", "video-feature-extraction");
    }
}
