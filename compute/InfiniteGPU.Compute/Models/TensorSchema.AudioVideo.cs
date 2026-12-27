using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private DenoisingStack BindAudioVideo()
    {
        const string video = "transformer.video.";
        const string sound = "transformer.audio.";
        var prompt = BindCausalPrompt(normalizeHeads: true);
        var config = AudioVideoDefinition.Measure(_tensors);
        int hidden = config.Width, audio = config.AudioWidth;
        int channels = (int)Shape(video + "x_embedder.proj.weight", 5)[1];
        int text = checked(prompt.Width * AudioVideoTransformer.Captures);
        int expansion = checked(hidden * 4);
        int audioHeads = audio / config.AudioHeadWidth;
        if (prompt.Depth % AudioVideoTransformer.Captures != 0 ||
            config.Layers != Count(sound + "blocks.", ".attn.q.weight") ||
            Has(video + "delta_embedder.mlp.0.weight") || Has(sound + "t_delta_embedder.0.weight"))
            throw new NotSupportedException("The selected diffusion graph expects the base joint denoiser.");

        Vector("text_encoder.norm.weight", prompt.Width);
        VideoFilter(video + "x_embedder.proj", hidden, channels, 1);
        VideoLinear(video + "t_embedder.mlp.0", hidden, 256);
        VideoLinear(video + "t_embedder.mlp.2", hidden, hidden);
        VideoLinear(video + "t_block.1", checked(6 * hidden), hidden);
        VideoMatrix(video + "text_conditioning_projection.projection.weight", hidden, text);
        VideoLinear(video + "y_embedder.y_proj.fc1", hidden, hidden);
        VideoLinear(video + "y_embedder.y_proj.fc2", hidden, hidden);
        Vector(video + "attention_y_norm.weight", hidden);
        foreach (var projection in new[] { "attn_proj", "mlp_proj", "final_proj" })
            VideoMatrix(video + "attn_res." + projection + ".weight", 1, hidden);
        Matrix(video + "final_layer.scale_shift_table", 2, hidden);
        VideoLinear(video + "final_layer.linear", channels, hidden);

        VideoLinear(sound + "x_embedder", audio, config.AudioChannels);
        Vector(sound + "y_norm.weight", text);
        VideoMatrix(sound + "y_proj.weight", audio, text);
        foreach (string key in new[] { "t_embedder.", "video_t_embedder." })
        {
            VideoLinear(sound + key + "0", audio, 128);
            VideoLinear(sound + key + "2", audio, audio);
        }
        VideoLinear(sound + "t_block", checked(9 * audio), audio);
        VideoLinear(sound + "av_audio_affine", checked(4 * audio), audio);
        VideoLinear(sound + "av_audio_gate", audio, audio);
        VideoLinear(sound + "av_video_affine", expansion, audio);
        VideoLinear(sound + "av_video_gate", hidden, audio);
        VideoLinear(sound + "proj_out", config.AudioChannels, audio);
        for (int i = 0; i < config.Layers; ++i)
        {
            string v = $"{video}blocks.{i}.";
            Matrix(v + "scale_shift_table", 6, hidden);
            VideoMatrix(v + "attn.qkv.weight", 3 * hidden, hidden);
            if (config.DenseAttention(i))
            {
                if (Has(v + "attn.beta_proj.weight") || Has(v + "attn.o_norm.weight"))
                    throw new NotSupportedException("Unexpected attention anchor layout.");
            }
            else
            {
                VideoLinear(v + "attn.beta_proj", hidden / config.HeadWidth, hidden);
                Vector(v + "attn.o_norm.weight", config.HeadWidth);
            }
            VideoLinear(v + "attn.output_gate", hidden, hidden);
            VideoLinear(v + "cross_attn.q_linear", hidden, hidden);
            VideoLinear(v + "cross_attn.kv_linear", 2 * hidden, hidden);
            foreach (string attention in new[] { v + "attn.", v + "cross_attn." })
            {
                Vector(attention + "q_norm.weight", hidden);
                Vector(attention + "k_norm.weight", hidden);
                VideoLinear(attention + "proj", hidden, hidden);
            }
            VideoLinear(v + "mlp.up_proj", expansion, hidden);
            VideoLinear(v + "mlp.gate_proj", expansion, hidden);
            VideoLinear(v + "mlp.down_proj", hidden, expansion);

            string a = $"{sound}blocks.{i}.";
            Matrix(a + "scale_shift_table", 9, audio);
            Matrix(a + "av_cross_attn.audio_table", 5, audio);
            Matrix(a + "av_cross_attn.video_table", 5, hidden);
            VideoMatrix(a + "mlp.fc1.weight", 4 * audio, audio);
            VideoMatrix(a + "mlp.fc2.weight", audio, 4 * audio);
            Gated(a + "attn.", audio, audio);
            Gated(a + "cross_attn.", audio, audio);
            Gated(a + "av_cross_attn.to_audio.", audio, hidden);
            Gated(a + "av_cross_attn.to_video.", hidden, audio);
        }
        return new(prompt.Depth, prompt.Width, prompt.Expansion, prompt.Attention, prompt.Heads, false,
            prompt.Embedding, config.Layers, hidden, expansion, 256)
        {
            AudioVideo = new(config, BindSubpixelVideo(channels), prompt.Key)
        };

        void Gated(string root, int query, int context)
        {
            VideoMatrix(root + "q.weight", audio, query);
            VideoMatrix(root + "k.weight", audio, context);
            VideoMatrix(root + "v.weight", audio, context);
            VideoMatrix(root + "out.weight", query, audio);
            Vector(root + "q_norm.weight", config.AudioHeadWidth);
            Vector(root + "k_norm.weight", config.AudioHeadWidth);
            VideoLinear(root + "head_gate", audioHeads, query);
        }
    }
}
