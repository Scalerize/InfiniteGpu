using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    // Text-only checkpoints can include the complete VAE. Conditioning via a reference
    // latent also requires a different timestep on its patches throughout denoising.
    private bool VideoConditioning(bool encoder)
    {
        if (_config.TryGetProperty("expand_timesteps", out var frames) &&
            frames.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new NotSupportedException("Invalid video timestep description.");
        bool canCondition = encoder && frames.ValueKind == JsonValueKind.True;
        if (!canCondition && _config.TryGetProperty("_class_name", out var name) &&
            name.ValueKind == JsonValueKind.String && name.GetString() == "WanImageToVideoPipeline")
            throw new NotSupportedException("The selected video model requires a separate image-conditioning network.");
        return canCondition;
    }

    private DenoisingStack Denoising(bool frame)
    {
        const string text = DenoisingStack.Stack;
        const string bias = DenoisingStack.Bias;
        const string norm = "text_encoder.encoder.final_layer_norm.weight";
        string embedding = Has("text_encoder.encoder.embed_tokens.weight")
            ? "text_encoder.encoder.embed_tokens.weight" : "text_encoder.shared.weight";
        int width = (int)Shape(embedding, 2)[1];
        int layers = Count(text, ".layer.0.SelfAttention.q.weight");
        int expanded = 0, attention = 0;
        var relative = Shape(text + "0" + bias, 2);
        int heads = (int)relative[1];
        bool shared = layers > 1 && !Has(text + "1" + bias);
        for (int i = 0; i < layers; ++i)
        {
            string root = $"{text}{i}.layer.";
            string path = root + "0.SelfAttention.";
            int inner = (int)Shape(path + "q.weight", 2)[0];
            if (inner % heads != 0) throw new NotSupportedException(TensorProgram.Incomplete);
            Matrix(path + "q.weight", inner, width);
            Matrix(path + "k.weight", inner, width);
            Matrix(path + "v.weight", inner, width);
            Matrix(path + "o.weight", width, inner);
            if (!shared || i == 0) Matrix(text + i + bias, relative[0], heads);
            else if (Has(text + i + bias)) throw new NotSupportedException(TensorProgram.Incomplete);
            Vector(root + "0.layer_norm.weight", width);
            Vector(root + "1.layer_norm.weight", width);
            string feed = root + "1.DenseReluDense.";
            int size = (int)Shape(feed + "wo.weight", 2)[1];
            Matrix(feed + "wo.weight", width, size);
            if (Has(feed + "wi_0.weight"))
            {
                Matrix(feed + "wi_0.weight", size, width);
                Matrix(feed + "wi_1.weight", size, width);
            }
            else Matrix(feed + "wi.weight", size, width);
            attention = Math.Max(attention, inner);
            expanded = Math.Max(expanded, size);
        }
        Vector(norm, width);
        const string stack = "transformer.blocks.";
        const string condition = "transformer.condition_embedder.";
        var patch = Shape("transformer.patch_embedding.weight", 5);
        int channels = (int)patch[0];
        int depth = Count(stack, ".attn2.to_k.weight");
        int expansion = 0;
        for (int i = 0; i < depth; ++i)
        {
            string root = $"{stack}{i}.";
            foreach (string op in new[] { "attn1.", "attn2." })
            {
                string key = root + op;
                ImageLinear(key + "to_q", channels, channels);
                ImageLinear(key + "to_k", channels, channels);
                ImageLinear(key + "to_v", channels, channels);
                ImageLinear(key + "to_out.0", channels, channels);
                Vector(key + "norm_q.weight", channels);
                Vector(key + "norm_k.weight", channels);
            }
            if (Has(root + "norm2.weight")) ImageNorm(root + "norm2", channels);
            int size = (int)Shape(root + "ffn.net.0.proj.weight", 2)[0];
            ImageLinear(root + "ffn.net.0.proj", size, channels);
            ImageLinear(root + "ffn.net.2", channels, size);
            expansion = Math.Max(expansion, size);
            if (!Shape(root + "scale_shift_table", 3).AsSpan().SequenceEqual([1L, 6L, channels]))
                throw new NotSupportedException(TensorProgram.Incomplete);
        }
        if (!Shape("transformer.scale_shift_table", 3).AsSpan().SequenceEqual([1L, 2L, channels]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        int frequency = (int)Shape(condition + "time_embedder.linear_1.weight", 2)[1];
        ImageLinear(condition + "time_embedder.linear_1", channels, frequency);
        ImageLinear(condition + "time_embedder.linear_2", channels, channels);
        ImageLinear(condition + "time_proj", checked(6 * channels), channels);
        ImageLinear(condition + "text_embedder.linear_1", channels, width);
        ImageLinear(condition + "text_embedder.linear_2", channels, channels);
        int output = checked((int)(patch[1] * patch[2] * patch[3] * patch[4]));
        ImageLinear("transformer.proj_out", output, channels);
        var decoder = BindVideoDecoder((int)patch[1]);
        return new(layers, width, expanded, attention, heads, shared, embedding, depth, channels, expansion, frequency)
        {
            Decoder = decoder, Encoder = frame ? BindVideoEncoder(decoder) : null
        };
    }
}
