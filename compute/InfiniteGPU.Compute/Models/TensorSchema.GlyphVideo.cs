using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private (int Width, int Positions, int Heads, int Layers, int Expansion) BindGlyphPrompt(int depth, int width, int key)
    {
        for (int i = 0; i < depth; i++)
        {
            string root = $"{DualStreamVideo.Language}{i}.self_attn.";
            Vector(root + "q_proj.bias", width);
            Vector(root + "k_proj.bias", key);
            Vector(root + "v_proj.bias", key);
        }
        var glyph = BindPromptEncoder("text_encoder_2.");
        RequireVideo(glyph.Embedding == "text_encoder_2.shared.weight" &&
            (glyph.Shared || glyph.Layers == 1) && glyph.Heads == Number("pooled_attention_heads"));
        for (int i = 0; i < glyph.Layers; i++)
        {
            string prefix = $"text_encoder_2.encoder.block.{i}.layer.";
            Matrix(prefix + "0.SelfAttention.q.weight", glyph.Attention, glyph.Width);
            Matrix(prefix + "1.DenseReluDense.wi_0.weight", glyph.Expansion, glyph.Width);
        }
        return (glyph.Width, DualStreamVideo.GlyphLength, glyph.Heads, glyph.Layers, glyph.Expansion);
    }

    private void BindTypedConditioning(int width, int glyph)
    {
        Matrix("transformer.cond_type_embed.weight", 3, width);
        const string text = "transformer.context_embedder_2.";
        VideoNorm(text + "norm", glyph);
        int inner = (int)Shape(text + "linear_1.weight", 2)[0];
        RequireVideo(inner <= Math.Max(2048, width));
        VideoLinear(text + "linear_1", inner, glyph);
        VideoLinear(text + "linear_2", inner, inner);
        VideoLinear(text + "linear_3", width, inner);
        const string image = "transformer.image_embedder.";
        int channels = (int)Shape(image + "norm_in.weight", 1)[0];
        VideoNorm(image + "norm_in", channels);
        VideoLinear(image + "linear_1", channels, channels, active: false);
        VideoLinear(image + "linear_2", width, channels, active: false);
        VideoNorm(image + "norm_out", width);
    }

    private (int[] Widths, int Residuals) BindShuffleDecoder(int channels)
    {
        const string root = "vae.decoder.";
        int width = VideoKernel(root + "conv_in.conv", channels);
        RequireVideo(width % channels == 0 && Count(root + "mid_block.resnets.", ".conv1.conv.weight") == 2);
        for (int i = 0; i < 2; i++) Residual($"{root}mid_block.resnets.{i}.", width);
        const string attention = root + "mid_block.attentions.0.";
        VideoGamma(attention + "norm", width);
        foreach (string op in new[] { "to_q", "to_k", "to_v", "proj_out" })
            RequireVideo(VideoKernel(attention + op, width, 1, 1) == width);
        const string blocks = root + "up_blocks.";
        int levels = Count(blocks, ".resnets.0.conv1.conv.weight");
        int residuals = Count(blocks + "0.resnets.", ".conv1.conv.weight");
        RequireVideo(levels is >= 3 and <= 6 && residuals is >= 2 and <= 12);
        var widths = new int[levels];
        for (int i = 0; i < levels; ++i)
        {
            string level = $"{blocks}{i}.";
            widths[i] = width;
            RequireVideo(Count(level + "resnets.", ".conv1.conv.weight") == residuals);
            for (int j = 0; j < residuals; j++) Residual($"{level}resnets.{j}.", width);
            string sampler = level + "upsamplers.0.conv.conv";
            RequireVideo(Has(sampler + ".weight") == (i + 1 < levels));
            if (i + 1 == levels) break;
            int expanded = VideoKernel(sampler, width);
            int factor = i < 2 ? 8 : 4;
            RequireVideo(expanded % factor == 0 && expanded % width == 0 &&
                (factor == 4 || width % factor == 0 && expanded / width % 2 == 0));
            width = expanded / factor;
        }
        VideoGamma(root + "norm_out", width);
        RequireVideo(VideoKernel(root + "conv_out.conv", width) == 3);
        return (widths, residuals);

        void Residual(string path, int size)
        {
            VideoGamma(path + "norm1", size);
            VideoGamma(path + "norm2", size);
            RequireVideo(VideoKernel(path + "conv1.conv", size) == size &&
                VideoKernel(path + "conv2.conv", size) == size && !Has(path + "conv_shortcut.weight"));
        }
    }
}
