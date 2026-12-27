using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Temporal residual blocks need a complete clip. An optional history
/// encoder permits windows, while a spatial-only VAE can decode a frame at a time.</summary>
public sealed record TemporalUnetLayout(int[] Widths, int[] Depths, int[] Heads, int IntroWidth, int HistoryWidth,
    int[] DecoderWidths)
{
    public const int Window = 8;

    internal static TemporalUnetLayout Create(UnetConfig config, StableVaeConfig vae, WeightSlice[] entries)
    {
        var levels = Enumerable.Range(0, config.BlockOutChannels.Length);
        int history = checked((int)entries.Where(t => t.Name.StartsWith("unet.", StringComparison.Ordinal) &&
            t.Name.EndsWith(".hidden_proj_in.weight", StringComparison.Ordinal))
            .Select(t => t.Dimensions[0]).DefaultIfEmpty().Max());
        return new(config.BlockOutChannels, levels.Select(config.Layers).ToArray(),
            levels.Select(config.Heads).ToArray(), config.TemporalProjectionWidth, history, vae.BlockOutChannels);
    }

    // Keep a materialized attention score tile bounded even if fused SDPA is unavailable.
    public static int QueryRows(int limit, long batch, int heads, long keys)
    {
        long scores = checked(batch * heads * keys);
        if (scores <= 0 || limit < 1) throw new InvalidDataException("Invalid attention tile extent.");
        return (int)Math.Min(limit, Math.Max(1L, (1 << 23) / scores));
    }

    public static long Sites(long remaining, long length, long width, int heads)
    {
        long sites = Math.Min((1 << 19) / checked(length * width), (1 << 23) / checked(heads * length * length));
        return Math.Min(remaining, Math.Max(1L, sites));
    }

    internal DiffusionWorkspace Estimate(DiffusionLayout geometry, RenderExtent size, long condition, long latent,
        long encoder, int tile)
    {
        if (size.ImageConditioning) throw new ArgumentException("This U-Net accepts a text sequence.");
        checked
        {
            long height = size.Height / geometry.SpatialScale, width = size.Width / geometry.SpatialScale;
            long active = HistoryWidth == 0 ? size.Frames : Math.Min(size.Frames, Window);
            long batch = 2 * active, context = geometry.ContextLength;
            long saved = batch * height * width * Widths[0], peak = 0;
            for (int level = 0; level < Widths.Length; level++)
            {
                long plane = height * width, rows = batch * plane, widthHere = Widths[level];
                long projections = level == 0 ? Math.Max(IntroWidth, widthHere) : widthHere;
                int heads = level == 0 ? Math.Max(8, Heads[level]) : Heads[level];
                long keys = Math.Max(plane, context);
                long scores = batch * heads * Math.Min(plane, QueryRows(tile, batch, heads, keys)) * keys;
                // The up path may still own every skip at this resolution.
                saved += rows * widthHere * (Depths[level] + (level + 1 == Widths.Length ? 0 : 1));
                long spatial = rows * 24 * widthHere + batch * Math.Min(plane, tile) * widthHere * 16 +
                    4 * batch * context * widthHere + 2 * scores;
                long length = HistoryWidth == 0 ? active : Window;
                long inner = Math.Max(projections, HistoryWidth);
                long sites = Sites(2 * plane, length, inner, heads);
                long temporal = rows * 12 * widthHere + 2 * length * plane * HistoryWidth +
                    sites * length * (24 * inner + 2 * heads * length);
                peak = Math.Max(peak, saved + Math.Max(spatial, temporal));
                height = (height + 1) / 2;
                width = (width + 1) / 2;
            }
            long pixels = (long)size.Height * size.Width, feature = 0, grid = pixels;
            foreach (int channels in DecoderWidths)
            {
                feature = Math.Max(feature, grid * channels);
                grid = (grid + 3) / 4;
            }
            long decode = latent + 14 * feature + (16L + 6L * size.Frames) * pixels;
            long denoise = peak + 16 * latent + condition * (1 + active);
            return new([encoder, sizeof(float) * denoise, sizeof(float) * decode],
                sizeof(float) * condition, sizeof(float) * latent);
        }
    }
}
