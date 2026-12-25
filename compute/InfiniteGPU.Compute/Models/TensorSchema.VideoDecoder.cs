using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private VideoDecoder BindVideoDecoder(int latent)
    {
        const string root = VideoDecoder.Root;
        RequireVideo(VideoKernel("vae.post_quant_conv", latent, 1, 1) == latent);
        int width = VideoKernel(root + "conv_in", latent);
        VideoMiddle(root, width);

        int channels = width;
        var levels = new VideoDecoderLevel[Count(VideoDecoder.Scales, ".resnets.0.conv1.weight")];
        for (int i = 0; i < levels.Length; ++i)
        {
            string level = VideoDecoder.Scales + i + ".";
            int input = channels;
            int units = Count(level + "resnets.", ".conv1.weight");
            for (int j = 0; j < units; j++)
            {
                int next = VideoResidual(level + "resnets." + j + ".", channels);
                RequireVideo(j == 0 || next == channels);
                channels = next;
            }
            bool residual = Has(level + "upsampler.resample.1.weight");
            string sampler = level + (residual ? "upsampler." : "upsamplers.0.");
            bool spatial = Has(sampler + "resample.1.weight");
            bool temporal = Has(sampler + "time_conv.weight");
            RequireVideo(spatial == (i + 1 < levels.Length) && (!temporal || spatial));
            if (temporal) RequireVideo(VideoKernel(sampler + "time_conv", channels, 3, 1) == checked(2 * channels));
            int output = spatial ? VideoSpatial(sampler + "resample.1", channels, 3) : channels;
            RequireVideo(!residual || (long)output * (temporal ? 8 : 4) % input == 0);
            levels[i] = new(input, channels, output, units, spatial, temporal, residual);
            channels = output;
        }
        VideoGamma(root + "norm_out", channels);
        int colors = VideoKernel(root + "conv_out", channels);
        int patch = (int)Math.Sqrt(colors / 3);
        RequireVideo(3L * patch * patch == colors);
        foreach (var name in _tensors.Keys)
            if (name.StartsWith(root, StringComparison.Ordinal) &&
                VideoDecoder.BlockOf(name, levels.Length + 2) == PipelineNetwork.Unused)
                throw new NotSupportedException(TensorProgram.Incomplete);
        return new(latent, width, patch, levels);
    }

    private int VideoResidual(string root, int input)
    {
        VideoGamma(root + "norm1", input);
        int channels = VideoKernel(root + "conv1", input);
        VideoGamma(root + "norm2", channels);
        RequireVideo(VideoKernel(root + "conv2", channels) == channels);
        if (input != channels || Has(root + "conv_shortcut.weight"))
            RequireVideo(VideoKernel(root + "conv_shortcut", input, 1, 1) == channels);
        return channels;
    }

    private int VideoKernel(string key, int input, int time = 3, int side = 3)
    {
        var shape = Shape(key + ".weight", 5);
        RequireVideo(shape.AsSpan(1).SequenceEqual([input, (long)time, side, side]));
        if (Has(key + ".bias")) Vector(key + ".bias", shape[0]);
        return (int)shape[0];
    }

    private int VideoSpatial(string key, int input, int side)
    {
        var shape = Shape(key + ".weight", 4);
        RequireVideo(shape.AsSpan(1).SequenceEqual([input, (long)side, side]));
        if (Has(key + ".bias")) Vector(key + ".bias", shape[0]);
        return (int)shape[0];
    }

    private void VideoGamma(string key, int channels) =>
        RequireVideo(Shape(key + ".gamma", 4).AsSpan().SequenceEqual([channels, 1L, 1, 1]));

    private static void RequireVideo(bool condition)
    {
        if (!condition) throw new NotSupportedException("The causal video autoencoder weights have incompatible dimensions.");
    }
}
