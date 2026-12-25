using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private VideoEncoder BindVideoEncoder(VideoDecoder decoder)
    {
        const string root = VideoEncoder.Root;
        int channels = VideoKernel(root + "conv_in", checked(3 * decoder.Patch * decoder.Patch));
        bool grouped = Has("vae." + VideoEncoder.Residual(0, 0, 1, true) + ".conv1.weight") ||
            Has("vae." + VideoEncoder.Sampler(0, 0, true) + ".resample.1.weight");
        var levels = new VideoEncoderLevel[decoder.Levels.Length];
        for (int i = 0; i < levels.Length; ++i)
        {
            int input = channels, units = decoder.Levels[^(i + 1)].Residuals - 1;
            for (int unit = 0; unit < units; ++unit)
            {
                string name = VideoEncoder.Residual(i, unit, units, grouped);
                int next = VideoResidual("vae." + name + ".", channels);
                RequireVideo(unit == 0 || channels == next);
                channels = next;
            }
            string sampler = "vae." + VideoEncoder.Sampler(i, units, grouped) + ".";
            bool spatial = Has(sampler + "resample.1.weight");
            bool temporal = Has(sampler + "time_conv.weight");
            RequireVideo(spatial == (i + 1 < levels.Length) && (!temporal || spatial));
            if (spatial) RequireVideo(VideoSpatial(sampler + "resample.1", channels, 3) == channels);
            if (temporal) RequireVideo(VideoKernel(sampler + "time_conv", channels, 3, 1) == channels);
            levels[i] = new(input, channels, units, spatial, temporal);
        }
        VideoMiddle(root, channels);
        VideoGamma(root + "norm_out", channels);
        int moments = checked(2 * decoder.Latent);
        RequireVideo(VideoKernel(root + "conv_out", channels) == moments &&
            VideoKernel("vae.quant_conv", moments, 1, 1) == moments);
        return new(grouped, levels);
    }

    private void VideoMiddle(string root, int width)
    {
        string mid = root + "mid_block.";
        RequireVideo(VideoResidual(mid + "resnets.0.", width) == width);
        RequireVideo(VideoResidual(mid + "resnets.1.", width) == width);
        RequireVideo(Shape(mid + "attentions.0.norm.gamma", 3).AsSpan().SequenceEqual([width, 1L, 1]));
        RequireVideo(VideoSpatial(mid + "attentions.0.to_qkv", width, 1) == checked(3 * width));
        RequireVideo(VideoSpatial(mid + "attentions.0.proj", width, 1) == width);
    }
}
