namespace InfiniteGPU.Compute.Planning;

public sealed record SubpixelLevel(int Channels, int Residuals, int Temporal, int Spatial);

/// <summary>Decoder geometry inferred from the convolution and shuffle factors,
/// independent of which denoising graph produced the latents.</summary>
public sealed record SubpixelVideo(int LatentChannels, int Width, int Residuals, SubpixelLevel[] Levels, int Patch)
{
    internal int TemporalScale => Levels.Aggregate(1, (n, level) => checked(n * level.Temporal));
    internal int SpatialScale => Levels.Aggregate(Patch, (n, level) => checked(n * level.Spatial));

    internal long DecoderElements(RenderExtent size, int tile)
    {
        checked
        {
            long width = size.Width / SpatialScale;
            int height = size.Height / SpatialScale, frames = (size.Frames - 1) / TemporalScale + 1;
            long latent = width * height * frames * LatentChannels;
            long peak = Scratch(Math.Max(Width, LatentChannels));
            int channels = Width;
            foreach (var level in Levels)
            {
                long unpacked = width * height * frames * level.Temporal * level.Spatial * level.Spatial * level.Channels;
                peak = Math.Max(peak, Scratch(channels) + 3 * unpacked);
                width *= level.Spatial;
                height *= level.Spatial;
                frames = (frames - 1) * level.Temporal + 1;
                channels = level.Channels;
                peak = Math.Max(peak, Scratch(channels));
            }
            return latent + peak + 12L * size.Height * size.Width * size.Frames;

            long Scratch(int c) => 4L * width * height * frames * c +
                VolumeSlab.Select(frames, height, tile).Scratch(width + 2, c, 3, 3, 3);
        }
    }
}
