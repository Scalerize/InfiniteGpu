using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private DenoisingStack BindParallelVideo()
    {
        const string prefix = "transformer.";
        const string blocks = prefix + "transformer_blocks.";
        const string refine = prefix + "context_refiner.";
        var language = ParallelVideoDefinition.Language(_config.GetProperty("text_config"), _tensors.Values);
        var tower = language.Shape;
        var patch = Shape(prefix + "x_embedder.weight", 5);
        int channels = (int)patch[0], height = (int)patch[3], width = (int)patch[4];
        int latent = (int)Shape("vae.decoder.conv_in.weight", 5)[1];
        int headWidth = (int)Shape(blocks + "0.attn.norm_q.weight", 1)[0];
        int layers = Count(blocks, ".attn.to_q.weight");
        int refiners = Count(refine, ".attn.to_q.weight");
        int visual = (int)Shape(blocks + "0.ff.net.2.weight", 2)[1];
        int context = (int)Shape(blocks + "0.ff_context.net.2.weight", 2)[1];
        int expansion = (int)Shape(refine + "0.ff.net.2.weight", 2)[1];
        int rows = (int)Shape(prefix + "proj_out.weight", 2)[0];
        int area = checked(latent * height * width);
        if (layers == 0 || refiners == 0 || patch[2] != 1 || channels % headWidth != 0 ||
            patch[1] != 2L * latent + 1 || rows % area != 0)
            throw new NotSupportedException("Invalid parallel patch prediction or conditioning layout.");

        Vector(prefix + "x_embedder.bias", channels);
        Vector(prefix + "context_embedder.0.weight", tower.Width);
        VideoLinear(prefix + "context_embedder.1", channels, tower.Width);
        Vector(prefix + "context_type_embedding", channels);
        VideoLinear(prefix + "time_embedder.linear_1", channels, 256);
        VideoLinear(prefix + "time_embedder.linear_2", channels, channels);
        VideoLinear(prefix + "norm_out.linear", checked(2 * channels), channels);
        VideoLinear(prefix + "proj_out", rows, channels);
        for (int i = 0; i < refiners; ++i)
        {
            string root = $"{refine}{i}.";
            Vector(root + "norm1.weight", channels);
            Vector(root + "norm2.weight", channels);
            Attention(root + "attn.", bias: false);
            VideoMatrix(root + "ff.net.0.proj.weight", checked(2 * expansion), channels);
            VideoMatrix(root + "ff.net.2.weight", channels, expansion);
        }
        for (int i = 0; i < layers; ++i)
        {
            string root = $"{blocks}{i}.";
            VideoLinear(root + "norm1.linear", checked(6 * channels), channels);
            Vector(root + "scale_shift_table_context", checked(6 * channels));
            string attention = root + "attn.";
            Attention(attention, bias: true);
            VideoMatrix(attention + "to_gate_compress.weight", channels, channels);
            Vector(attention + "norm_added_q.weight", headWidth);
            Vector(attention + "norm_added_k.weight", headWidth);
            foreach (string op in new[] { "add_q_proj", "add_k_proj", "add_v_proj", "to_add_out" })
                VideoLinear(attention + op, channels, channels);
            VideoLinear(root + "ff.net.0.proj", visual, channels);
            VideoLinear(root + "ff.net.2", channels, visual);
            VideoLinear(root + "ff_context.net.0.proj", context, channels);
            VideoLinear(root + "ff_context.net.2", channels, context);
        }

        var decoder = BindVideoDecoder(latent);
        return new(tower.Layers - ParallelVideo.SkipLayers, tower.Width, language.IntermediateSize, tower.QueryWidth,
            tower.Heads, false, WeightLayout.Tokens(tower), layers, channels, visual, 256)
        {
            Parallel = new(language, headWidth, height, width, refiners, expansion, context, rows / area),
            Decoder = decoder, Encoder = BindVideoEncoder(decoder)
        };

        void Attention(string root, bool bias)
        {
            Vector(root + "norm_q.weight", headWidth);
            Vector(root + "norm_k.weight", headWidth);
            foreach (string op in new[] { "to_q", "to_k", "to_v", "to_out.0" })
            {
                if (bias) VideoLinear(root + op, channels, channels);
                else VideoMatrix(root + op + ".weight", channels, channels);
            }
        }
    }
}
