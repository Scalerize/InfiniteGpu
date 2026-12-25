using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

/// <summary>Pixel and sampling constraints come from the processor. The server may further
/// constrain the working resolution. All sizes are rounded to complete spatial merge groups.</summary>
public sealed record HybridVisionSampling(int MinPixels = 1, long MaxPixels = long.MaxValue, double Fps = 0,
    int MinFrames = 1, int MaxFrames = int.MaxValue, bool CapPixelsPerFrame = false, int MaxVideoTokens = int.MaxValue)
{
    // A token budget counts spatial merge groups, each spanning one temporal patch.
    // The corresponding pixel counts below are per group of frames.
    public bool PadToGrid { get; init; }

    public static HybridVisionSampling Read(JsonElement source, IVisionPatches model)
    {
        int Int(string key, int fallback) => source.TryGetProperty(key, out var item) &&
            item.ValueKind != JsonValueKind.Null ? item.GetInt32() : fallback;
        bool Enabled(string key) => source.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.True;
        var size = source.TryGetProperty("size", out var pixels) ? pixels : source;
        int min = size.TryGetProperty("shortest_edge", out var small) ? small.GetInt32() : Int("min_pixels", 1);
        long max = size.TryGetProperty("longest_edge", out var large) ? large.GetInt64() :
            source.TryGetProperty("max_pixels", out var maxPixels) ? maxPixels.GetInt64() : long.MaxValue;
        bool pad = source.TryGetProperty("min_image_tokens", out _) || source.TryGetProperty("max_image_tokens", out _);
        if (pad)
        {
            if (Int("patch_expand_factor", 1) != 1 || Enabled("cap_pixels_per_frame"))
                throw new InvalidDataException("Unsupported visual token layout.");
            int area = checked(model.Factor * model.Factor);
            min = checked(Int("min_image_tokens", 1) * area);
            max = (long)Int("max_image_tokens", int.MaxValue) * area;
        }
        int minFrames = Int("min_frames", 1), maxFrames = Int("max_frames", int.MaxValue);
        double fps = source.TryGetProperty("fps", out var rate) && rate.ValueKind == JsonValueKind.Number ? rate.GetDouble() : 0;
        int tokens = Int("max_video_tokens", int.MaxValue);
        if (min < 1 || max < min || minFrames < 1 || maxFrames < minFrames || tokens < 1 || !double.IsFinite(fps) ||
            fps < 0 || Int("patch_size", model.PatchSize) != model.PatchSize ||
            Int("temporal_patch_size", model.TemporalPatchSize) != model.TemporalPatchSize ||
            Int("merge_size", model.Merge) != model.Merge)
            throw new InvalidDataException("Mismatched visual processor.");
        return new(min, max, fps, minFrames, maxFrames, Enabled("cap_pixels_per_frame"), tokens) { PadToGrid = pad };
    }

    public int Samples(int length, double sourceRate)
    {
        if (length < 1 || !double.IsFinite(sourceRate) || sourceRate <= 0)
            throw new InvalidDataException("Missing video clock.");
        double count = Fps == 0 ? length : Math.Floor(length / sourceRate * Fps);
        return (int)Math.Min(length, Math.Clamp(count, MinFrames, MaxFrames));
    }

    internal long PixelLimit(int factor, int frames)
    {
        if (!CapPixelsPerFrame) return MaxPixels;
        long cap = checked((long)MaxVideoTokens * factor * factor);
        long perFrame = Math.Max(Math.Min(cap, MaxPixels / frames), (long)(MinPixels * 1.05));
        return checked(perFrame * frames);
    }

    /// <summary>Maximum spatial allocation for this source. For a photo the resize is exact. For video the
    /// sampled frame count is known only after decoding the clock. A downscale always fits in the rounded
    /// source area, and the largest upscale occurs for one frame. This bound is independent of clip length.</summary>
    public int MaxGroupPixels(int height, int width, int factor, int temporal, int maxImagePixels, int maxImageSide,
        bool video)
    {
        if (!video)
        {
            var photo = Resize(height, width, 1, factor, 1, maxImagePixels, maxImageSide);
            return checked(photo.Height * photo.Width);
        }
        if (height <= 0 || width <= 0 || factor <= 0 || temporal <= 0) throw new ArgumentOutOfRangeException();
        if (PadToGrid)
        {
            var canvas = Canvas(height, width, factor, 1);
            return (int)Math.Min(Math.Min(Math.Min(maxImagePixels, (long)maxImageSide * maxImageSide), MaxPixels),
                canvas.Height * canvas.Width);
        }
        EnlargeSmallFrame(ref height, ref width, factor, temporal);
        double h = Math.Round((double)height / factor), w = Math.Round((double)width / factor);
        double pixels = h * w * factor * factor;
        if (pixels * temporal < MinPixels)
        {
            double enlarge = Math.Sqrt(MinPixels / ((double)height * width)) / factor;
            pixels = Math.Max(pixels, Math.Ceiling(height * enlarge) * Math.Ceiling(width * enlarge) * factor * factor);
        }
        return (int)Math.Min(Math.Min(maxImagePixels, (long)maxImageSide * maxImageSide), pixels);
    }

    private static void EnlargeSmallFrame(ref int height, ref int width, int factor, int temporal)
    {
        if (temporal <= 1 || Math.Min(height, width) >= factor) return;
        double scale = (double)factor / Math.Min(height, width);
        height = checked((int)(height * scale));
        width = checked((int)(width * scale));
    }

    private (double Height, double Width) Canvas(int height, int width, int factor, int groups)
    {
        double Align(double size) => Math.Ceiling(size / factor) * factor;
        double h = Align(height), w = Align(width);
        if (h * w * groups >= MinPixels) return (h, w);
        double scale = Math.Sqrt(MinPixels / ((double)groups * height * width));
        return (Align(height * scale), Align(width * scale));
    }

    private (int Height, int Width) PaddedSize(int height, int width, int factor, int groups,
        int maxImagePixels, int maxImageSide)
    {
        long area = Math.Min(maxImagePixels, MaxPixels / groups);
        if (area < (long)factor * factor) throw new InvalidDataException("Missing visual token budget.");
        var (h, w) = Canvas(height, width, factor, groups);
        if (h * w <= area && Math.Max(h, w) <= maxImageSide) return ((int)h, (int)w);

        // Find the largest aspect-preserving rectangle whose padded grid still fits.
        int low = 1, high = Math.Min(height, maxImageSide), bestHeight = factor, bestWidth = factor;
        long Align(long size) => (1 + (size - 1) / factor) * factor;
        while (low <= high)
        {
            int mid = low + (high - low) / 2;
            long y = Align(mid), x = Align(Math.Max(1L, (long)width * mid / height));
            if (Math.Max(x, y) <= maxImageSide && x * y <= area)
            {
                bestHeight = (int)y;
                bestWidth = (int)x;
                low = mid + 1;
            }
            else high = mid - 1;
        }
        return (bestHeight, bestWidth);
    }

    public (int Height, int Width) Resize(int height, int width, int frames, int factor, int temporal,
        int maxImagePixels, int maxImageSide)
    {
        if (height < 1 || width < 1 || frames <= 0 || factor < 1 || temporal < 1 ||
            maxImageSide < factor || maxImagePixels < (long)factor * factor)
            throw new InvalidDataException("A visual patch group exceeds the available resolution.");
        if (PadToGrid)
            return PaddedSize(height, width, factor, 1 + (frames - 1) / temporal, maxImagePixels, maxImageSide);
        EnlargeSmallFrame(ref height, ref width, factor, temporal);

        long effective = Math.Max(1L, (long)Math.Round((double)frames / temporal)) * temporal;
        long limit = PixelLimit(factor, frames);
        long area = Math.Min(maxImagePixels, limit / effective);
        if (area < (long)factor * factor) throw new InvalidDataException("Missing visual pixel budget.");
        double ratio = (double)factor * factor;
        double h = Math.Round((double)height / factor), w = Math.Round((double)width / factor);
        double pixels = h * w * ratio * effective;
        if (pixels > limit || pixels < MinPixels)
        {
            double scale = Math.Sqrt((pixels > limit ? limit : MinPixels) / ((double)frames * height * width)) / factor;
            h = pixels > limit ? Math.Floor(height * scale) : Math.Ceiling(height * scale);
            w = pixels > limit ? Math.Floor(width * scale) : Math.Ceiling(width * scale);
        }
        h = Math.Max(1, h);
        w = Math.Max(1, w);
        int side = maxImageSide / factor;
        long groups = area / ((long)factor * factor);
        double fit = Math.Min(side / Math.Max(h, w), Math.Sqrt(groups / (h * w)));
        if (fit < 1)
        {
            h = Math.Max(1, Math.Floor(h * fit));
            w = Math.Max(1, Math.Floor(w * fit));
        }
        if (h * w > groups)
        {
            if (h > w) h = Math.Floor(groups / w);
            else w = Math.Floor(groups / h);
        }
        return (checked((int)h * factor), checked((int)w * factor));
    }
}
