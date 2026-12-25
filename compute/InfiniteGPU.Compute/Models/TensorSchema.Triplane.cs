using System.Text.Json;
using System.Text.Json.Nodes;
using static InfiniteGPU.Compute.Models.TriplaneConfiguration;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram? Triplane()
    {
        if (!Has(Queries) || !Has(Upsampler + ".weight") || !Has(Stack + "0.attn2.to_k.weight")) return null;
        int expansion = (int)Shape(Stack + "0.ff.net.2.weight", 2)[1];
        int upscale = (int)Shape(Upsampler + ".weight", 4)[2];
        var model = TriplaneConfiguration.Bind(_config, expansion, upscale);
        BindPlaneImage(model.Image);
        BindPlanes(model);
        Resolved[Implementation] = JsonSerializer.SerializeToNode(model, SpatialGeneration.Options);
        return Model(Implementation, "image-to-3d");
    }

    private void BindPlaneImage(TriplaneImage image)
    {
        int side = image.PretrainingSize / image.Patch;
        int width = image.Width;
        const string stem = Encoder + "embeddings.";
        Kernel(stem + "patch_embeddings.projection.weight", width, 3, image.Patch, image.Patch);
        Vector(stem + "patch_embeddings.projection.bias", width);
        if (!Shape(stem + "cls_token", 3).AsSpan().SequenceEqual([1L, 1, width]) ||
            !Shape(stem + "position_embeddings", 3).AsSpan().SequenceEqual([1L, 1L + (long)side * side, width]) ||
            Count(VisionLayers, ".attention.attention.query.weight") != image.Layers)
            throw new NotSupportedException(TensorProgram.Incomplete);
        for (int i = 0; i < image.Layers; ++i)
        {
            string layer = $"{VisionLayers}{i}.";
            BindPatchLayer(layer, width, image.Expansion);
            foreach (string key in new[] { "query", "key", "value" })
                if (Has(layer + "attention.attention." + key + ".bias") != image.Bias)
                    throw new NotSupportedException(TensorProgram.Incomplete);
            Vector(layer + "layernorm_before.bias", width);
            Vector(layer + "layernorm_after.bias", width);
            Vector(layer + "attention.output.dense.bias", width);
            Vector(layer + "intermediate.dense.bias", image.Expansion);
            Vector(layer + "output.dense.bias", width);
        }
        ImageNorm(Encoder + "layernorm", width);
        Vector(Encoder + "layernorm.bias", width);
    }

    private void BindPlanes(TriplaneConfiguration model)
    {
        var planes = model.Planes;
        int width = planes.Width, hidden = planes.Inner;
        Kernel(Queries, 3, width, planes.Side, planes.Side);
        if (Count(Stack, ".norm1.weight") != planes.Layers) throw new NotSupportedException(TensorProgram.Incomplete);
        ImageNorm("backbone.norm", width);
        Vector("backbone.norm.bias", width);
        Linear("backbone.proj_in", hidden, width);
        for (int i = 0; i < planes.Layers; ++i)
        {
            string root = $"{Stack}{i}.";
            for (int norm = 1; norm <= 3; ++norm)
            {
                ImageNorm(root + "norm" + norm, hidden);
                Vector(root + "norm" + norm + ".bias", hidden);
            }
            AttentionLayer(root + "attn1.", hidden);
            AttentionLayer(root + "attn2.", model.Image.Width);
            Linear(root + "ff.net.0.proj", checked(2 * planes.Expansion), hidden);
            Linear(root + "ff.net.2", hidden, planes.Expansion);
        }
        Linear("backbone.proj_out", width, hidden);
        Kernel(Upsampler + ".weight", width, planes.Channels, planes.Upscale, planes.Upscale);
        Vector(Upsampler + ".bias", planes.Channels);
        var field = model.Field;
        if (field.Layers >= _tensors.Count) throw new NotSupportedException(TensorProgram.Incomplete);
        for (int i = 0; i <= field.Layers; ++i)
            Linear(Decoder + checked(2 * i), i == field.Layers ? 4 : field.Hidden,
                i == 0 ? field.Features : field.Hidden, field.Bias);

        void AttentionLayer(string path, int context)
        {
            Linear(path + "to_q", hidden, hidden, planes.Bias);
            Linear(path + "to_k", hidden, context, planes.Bias);
            Linear(path + "to_v", hidden, context, planes.Bias);
            Linear(path + "to_out.0", hidden, hidden);
        }

        void Linear(string path, int output, int input, bool bias = true)
        {
            ImageLinear(path, output, input);
            if (Has(path + ".bias") != bias) throw new NotSupportedException(TensorProgram.Incomplete);
        }
    }
}
