namespace InfiniteGPU.Compute.Planning;

public readonly record struct VideoEncoderLevel(int Input, int Channels, int Residuals, bool Spatial, bool Temporal);

/// <summary>Geometry of the reference-image path only. A complete VAE on a text-only
/// checkpoint contributes no encoder weights or activation reserve.</summary>
public sealed record VideoEncoder(bool Grouped, VideoEncoderLevel[] Levels)
{
    internal const string Root = "vae.encoder.";

    public static string Residual(int level, int unit, int count, bool grouped) =>
        grouped ? $"encoder.down_blocks.{level}.resnets.{unit}" :
            $"encoder.down_blocks.{checked(level * (count + 1) + unit)}";

    public static string Sampler(int level, int count, bool grouped) =>
        grouped ? $"encoder.down_blocks.{level}.downsampler" :
            $"encoder.down_blocks.{checked(level * (count + 1) + count)}";

    internal long Workspace(RenderExtent size, DiffusionLayout layout, int tile)
    {
        checked
        {
            int height = size.Height / layout.OutputPatch, width = size.Width / layout.OutputPatch;
            int channels = Math.Max(Levels[0].Input, 3 * layout.OutputPatch * layout.OutputPatch);
            long area = (long)(size.Height / layout.SpatialScale) * (size.Width / layout.SpatialScale);
            int rows = VolumeSlab.ConditioningTile(height, width, channels, area, tile);
            long peak = (long)height * width * Levels[0].Input + Scratch(channels);
            foreach (var level in Levels)
            {
                long plane = (long)height * width;
                long input = plane * level.Input, hidden = plane * level.Channels;
                // The original input feeds the shortcut, one residual state survives across
                // units, and a projected skip can outlive both causal convolutions.
                long residual = input + 4 * hidden + Scratch(Math.Max(level.Input, level.Channels));
                peak = Math.Max(peak, residual);
                if (level.Spatial)
                {
                    long padded = (long)(height + 1) * (width + 1) * level.Channels;
                    long downsample = input + hidden + padded + 10 * (hidden / 4);
                    peak = Math.Max(peak, downsample);
                }
                // A temporal shortcut pads the single reference frame before averaging.
                long shortcut = (level.Temporal ? 5 : 2) * input + 3 * hidden;
                peak = Math.Max(peak, shortcut);
                if (level.Spatial)
                {
                    height /= 2;
                    width /= 2;
                }
            }
            if ((long)height * width != area) throw new InvalidDataException("Invalid video encoder scale.");
            int last = Levels[^1].Channels;
            long scores = 2L * Math.Min(rows, area) * area;
            peak = Math.Max(peak, area * (13L * last + 6L * layout.LatentChannels) + Math.Max(Scratch(last), scores));
            return peak;

            long Scratch(int widthInChannels) =>
                VolumeSlab.Select(1, height, rows).Scratch(width, widthInChannels, 3, 3, 3);
        }
    }
}
