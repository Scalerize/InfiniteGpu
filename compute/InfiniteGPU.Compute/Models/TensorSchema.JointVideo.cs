using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private DenoisingStack BindJointVideo()
    {
        var text = BindPromptEncoder();
        const string model = "transformer.";
        const string blocks = model + "transformer_blocks.";
        var patch = Shape(model + "patch_embed.proj.weight", 4);
        int width = (int)patch[0], channels = (int)patch[1], stride = (int)patch[2];
        if (stride != patch[3]) throw new NotSupportedException(TensorProgram.Incomplete);
        Vector(model + "patch_embed.proj.bias", width);
        int layers = Count(blocks, ".attn1.to_q.weight");
        int head = (int)Shape(blocks + "0.attn1.norm_q.weight", 1)[0];
        if (head % 16 != 0 || width % head != 0)
            throw new NotSupportedException("The joint attention head cannot be split into three rotary axes.");
        int time = (int)Shape(model + "time_embedding.linear_1.weight", 2)[0];
        int expansion = checked(4 * width);
        VideoLinear(model + "time_embedding.linear_1", time, width);
        VideoLinear(model + "time_embedding.linear_2", time, time);
        VideoLinear(model + "patch_embed.text_proj", width, text.Width);
        for (int i = 0; i < layers; ++i)
        {
            string root = $"{blocks}{i}.";
            foreach (string key in new[] { "norm1.", "norm2." })
            {
                VideoLinear(root + key + "linear", checked(6 * width), time);
                VideoNorm(root + key + "norm", width);
            }
            foreach (string key in new[] { "to_q", "to_k", "to_v", "to_out.0" })
                VideoLinear(root + "attn1." + key, width, width);
            VideoNorm(root + "attn1.norm_q", head);
            VideoNorm(root + "attn1.norm_k", head);
            VideoLinear(root + "ff.net.0.proj", expansion, width);
            VideoLinear(root + "ff.net.2", width, expansion);
        }
        VideoNorm(model + "norm_final", width);
        VideoLinear(model + "norm_out.linear", checked(2 * width), time);
        VideoNorm(model + "norm_out.norm", width);
        VideoLinear(model + "proj_out", checked(channels * stride * stride), width);
        return new(text.Layers, text.Width, text.Expansion, text.Attention, text.Heads, text.Shared,
            text.Embedding, layers, width, expansion, time)
            { TextSections = true, Joint = BindSpatialDecoder(channels, stride, head) };
    }

    private JointVideo BindSpatialDecoder(int channels, int stride, int head)
    {
        var (widths, residuals) = BindVideoDecoder(channels, "conv_shortcut", "conv", 4,
            "norm_out", SpatialNorm);
        return new(channels, stride, head, widths, residuals);

        void SpatialNorm(string path, int size)
        {
            VideoNorm(path + ".norm_layer", size);
            VideoFilter(path + ".conv_y.conv", size, channels, 1);
            VideoFilter(path + ".conv_b.conv", size, channels, 1);
        }
    }
}
