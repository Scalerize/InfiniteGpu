using System.Text.Json;
using InfiniteGPU.Compute.Hub;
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

    private (int Layers, int Width, int Expansion, int Attention, int Heads, bool Shared, string Embedding)
        BindPromptEncoder(string role = "text_encoder.")
    {
        string text = role + "encoder.block.";
        const string bias = DenoisingStack.Bias;
        string norm = role + "encoder.final_layer_norm.weight";
        string embedding = Has(role + "encoder.embed_tokens.weight")
            ? role + "encoder.embed_tokens.weight" : role + "shared.weight";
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
        return (layers, width, expanded, attention, heads, shared, embedding);
    }

    private DenoisingStack Denoising(bool frame)
    {
        void Linear(string path, int output, int input)
        {
            VideoMatrix(path + ".weight", output, input);
            ImageBias(path, output);
        }

        var (layers, width, expanded, attention, heads, shared, embedding) = BindPromptEncoder();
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
                Linear(key + "to_q", channels, channels);
                Linear(key + "to_k", channels, channels);
                Linear(key + "to_v", channels, channels);
                Linear(key + "to_out.0", channels, channels);
                Vector(key + "norm_q.weight", channels);
                Vector(key + "norm_k.weight", channels);
            }
            if (Has(root + "norm2.weight")) ImageNorm(root + "norm2", channels);
            int size = (int)Shape(root + "ffn.net.0.proj.weight", 2)[0];
            Linear(root + "ffn.net.0.proj", size, channels);
            Linear(root + "ffn.net.2", channels, size);
            expansion = Math.Max(expansion, size);
            if (!Shape(root + "scale_shift_table", 3).AsSpan().SequenceEqual([1L, 6L, channels]))
                throw new NotSupportedException(TensorProgram.Incomplete);
        }
        if (!Shape("transformer.scale_shift_table", 3).AsSpan().SequenceEqual([1L, 2L, channels]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        int frequency = (int)Shape(condition + "time_embedder.linear_1.weight", 2)[1];
        Linear(condition + "time_embedder.linear_1", channels, frequency);
        Linear(condition + "time_embedder.linear_2", channels, channels);
        Linear(condition + "time_proj", checked(6 * channels), channels);
        Linear(condition + "text_embedder.linear_1", channels, width);
        Linear(condition + "text_embedder.linear_2", channels, channels);
        int output = checked((int)(patch[1] * patch[2] * patch[3] * patch[4]));
        Linear("transformer.proj_out", output, channels);
        var boundary = DiffusionArchitecture.Boundary(_config);
        if (boundary != null) MatchDenoisers();
        var streams = VideoStreams.Read(_config);
        if (streams != null && (boundary != null || frame))
            throw new NotSupportedException("The selected video streams require one text-conditioned denoiser.");
        if (streams is { Paired: true })
        {
            if (!Shape("transformer.auxiliary.patch_embedding.weight", 5).AsSpan().SequenceEqual(patch) ||
                !Shape("transformer.auxiliary.scale_shift_table", 3).AsSpan().SequenceEqual([1L, 2L, channels]))
                throw new NotSupportedException("The two latent streams have incompatible geometry.");
            Vector("transformer.auxiliary.patch_embedding.bias", channels);
            Vector("transformer.auxiliary.embeddings." + streams.Auxiliary, channels);
            VideoLinear("transformer.auxiliary.proj_in", channels, channels);
            VideoLinear("transformer.auxiliary.proj_out", output, channels);
        }
        else if (_tensors.Keys.Any(k => k.StartsWith("transformer.auxiliary.", StringComparison.Ordinal)))
            throw new NotSupportedException("An auxiliary stream is missing its operator declaration.");
        var decoder = BindVideoDecoder((int)patch[1]);
        return new(layers, width, expanded, attention, heads, shared, embedding, depth, channels, expansion, frequency)
        {
            TextSections = true,
            Decoder = decoder, Encoder = frame ? BindVideoEncoder(decoder) : null, ExpertBoundary = boundary, Streams = streams,
            ExpertPartitionVersion = boundary.HasValue ? DenoisingStack.ExpertVersion : null
        };
    }

    private void MatchDenoisers()
    {
        const string first = "transformer.", second = "transformer_2.";
        foreach (var (key, tensor) in _tensors)
        {
            if (LowRankProjection.IsFactor(key)) continue;
            string pair;
            if (key.StartsWith(first, StringComparison.Ordinal)) pair = second + key[first.Length..];
            else if (key.StartsWith(second, StringComparison.Ordinal)) pair = first + key[second.Length..];
            else continue;
            if (!_tensors.TryGetValue(pair, out var other) || !other.Dimensions.AsSpan().SequenceEqual(tensor.Dimensions))
                throw new NotSupportedException("The two noise experts have incompatible parameter shapes.");
        }
    }
}
