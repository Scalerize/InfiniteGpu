using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private SubpixelVideo BindSubpixelVideo(int latents)
    {
        const string prefix = "vae.decoder.";
        const string blocks = prefix + "up_blocks.";
        int count = Count(blocks, ".upsamplers.0.conv.conv.weight");
        int width = (int)Shape(prefix + "conv_in.conv.weight", 5)[0];
        int output = (int)Shape(prefix + "conv_out.conv.weight", 5)[0];
        int patch = (int)Math.Sqrt(output / 3);
        if (count is < 1 or > 12 || patch is < 1 or > 16 || output != 3 * patch * patch)
            throw new NotSupportedException(TensorProgram.Incomplete);
        Vector("vae.latents_mean", latents);
        Vector("vae.latents_std", latents);
        VideoFilter(prefix + "conv_in.conv", width, latents, 3);
        int middle = CheckResiduals(prefix + "mid_block.", width);
        var levels = new SubpixelLevel[count];
        int channels = width;
        for (int i = 0; i < count; ++i)
        {
            string root = $"{blocks}{i}.";
            string up = root + "upsamplers.0.conv.conv";
            int shuffled = (int)Shape(up + ".weight", 5)[0];
            int next = (int)Shape(root + "resnets.0.conv1.conv.weight", 5)[0];
            VideoFilter(up, shuffled, channels, 3);
            int factor = shuffled / next;
            if (factor is not (2 or 4 or 8) || shuffled % next != 0 || channels % next != 0 ||
                Has(root + "conv_in.conv1.conv.weight"))
                throw new NotSupportedException("Unsupported subpixel video transition.");
            levels[i] = new(next, CheckResiduals(root, next), factor == 4 ? 1 : 2, factor == 2 ? 1 : 2);
            channels = next;
        }
        VideoFilter(prefix + "conv_out.conv", output, channels, 3);
        return new(latents, width, middle, levels, patch);

        int CheckResiduals(string path, int size)
        {
            int depth = Count(path + "resnets.", ".conv1.conv.weight");
            if (depth < 1) throw new NotSupportedException(TensorProgram.Incomplete);
            for (int i = 0; i < depth; ++i)
            {
                string layer = $"{path}resnets.{i}.";
                VideoFilter(layer + "conv1.conv", size, size, 3);
                VideoFilter(layer + "conv2.conv", size, size, 3);
                if (Has(layer + "scale_shift_table") || Has(layer + "per_channel_scale1") ||
                    Has(layer + "per_channel_scale2") || Has(layer + "conv_shortcut.weight"))
                    throw new NotSupportedException("Unexpected subpixel decoder conditioning.");
            }
            return depth;
        }
    }
}
