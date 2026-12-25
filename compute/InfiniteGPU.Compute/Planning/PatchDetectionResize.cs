using System.Text.Json;

namespace InfiniteGPU.Compute.Planning;

/// <summary>The shorter and longer sides constrain an aspect-preserving resize.
/// Explicit width and height instead describe a fixed grid. Both paths use the same
/// geometry at admission and when checking a resumed frame on another worker.</summary>
public sealed record PatchDetectionResize(int Short, int Long, int Step, bool Fixed = false, bool Enabled = true,
    bool Fit = false, bool RoundedEdge = false)
{
    internal static PatchDetectionResize FromModel(JsonElement config, int height, int width, int patch)
    {
        // Transformers introduced grid rounding in 4.37 and stopped deriving the long
        // edge from the rounded short edge in 4.42. Preserve the checkpoint's convention.
        Version? version = null;
        if (config.TryGetProperty("transformers_version", out var entry) && entry.ValueKind == JsonValueKind.String)
        {
            string[] parts = entry.GetString()!.Split('.', 3);
            if (parts.Length >= 2) Version.TryParse(parts[0] + "." + parts[1], out version);
        }
        bool align = version == null || version >= new Version(4, 37);
        return new(Math.Min(height, width), Math.Max(height, width), align ? patch : 1,
            RoundedEdge: version != null && version < new Version(4, 42));
    }

    public void Validate()
    {
        if (Short < 1 || Long < 1 || Step < 1 || Fixed && Fit || !Fixed && !Fit && Short > Long)
            throw new InvalidDataException("Invalid detector image size.");
    }

    public PatchDetectionResize WithProcessor(JsonElement source)
    {
        int Read(JsonElement element, string key, int fallback) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var item) &&
            item.ValueKind != JsonValueKind.Null ? item.GetInt32() : fallback;
        bool enabled = !source.TryGetProperty("do_resize", out var flag) || flag.GetBoolean();
        int step = Read(source, "size_divisor", Step);
        source.TryGetProperty("size", out var size);
        bool fixedSize = size.ValueKind == JsonValueKind.Object && size.TryGetProperty("height", out _) &&
            size.TryGetProperty("width", out _);
        bool fit = size.ValueKind == JsonValueKind.Object && size.TryGetProperty("max_height", out _) &&
            size.TryGetProperty("max_width", out _);
        int height = size.ValueKind == JsonValueKind.Number ? size.GetInt32() :
            Read(size, fixedSize ? "height" : fit ? "max_height" : "shortest_edge", Short);
        int width = Read(size, fixedSize ? "width" : fit ? "max_width" : "longest_edge", Read(source, "max_size", Long));
        var result = new PatchDetectionResize(height, width, step, fixedSize, enabled, fit, RoundedEdge);
        result.Validate();
        return result;
    }

    public long PixelBound(int maxImagePixels, int maxImageSide)
    {
        // Rounding an ideal short edge up by half a pixel can also expand the other edge.
        // For each integer s the area is bounded by s² * Long / (s - 0.5), increasing for s >= 1.
        long extra = RoundedEdge && !Fixed && !Fit ? (Long + 2L * Short - 2) / (2L * Short - 1) : 0;
        long maximum = !Enabled && maxImagePixels > 0 ? maxImagePixels : checked(Short * (Long + extra));
        if (maxImagePixels > 0) maximum = Math.Min(maximum, maxImagePixels);
        if (maxImageSide > 0) maximum = Math.Min(maximum, (long)maxImageSide * maxImageSide);
        return maximum;
    }

    public (int Height, int Width) Resolve(int height, int width, int maxImagePixels, int maxImageSide)
    {
        if (height < 1 || width < 1 || (long)height * width > maxImagePixels)
            throw new InvalidDataException("Invalid source dimensions.");
        if (Enabled && Fixed) (height, width) = (Short, Long);
        else if (Enabled && Fit)
        {
            double scale = Math.Min((double)Short / height, (double)Long / width);
            (height, width) = (checked((int)(scale * height)), checked((int)(scale * width)));
        }
        else if (Enabled)
        {
            int shortest = Math.Min(height, width), longest = Math.Max(height, width);
            bool limited = (long)longest * Short > (long)shortest * Long;
            int small = limited ? (int)Math.Round((double)Long * shortest / longest) : Short;
            int big = limited && !RoundedEdge ? Long : checked((int)((long)small * longest / shortest));
            small = small / Step * Step;
            big = big / Step * Step;
            (height, width) = height <= width ? (small, big) : (big, small);
        }
        if (width < 1 || height < 1 || Math.Max(width, height) > maxImageSide ||
            (long)width * height > PixelBound(maxImagePixels, maxImageSide))
            throw new InvalidDataException("Detector image exceeds the configured pixel budget.");
        return (height, width);
    }
}
