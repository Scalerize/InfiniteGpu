using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Pipelines.Runtime;
using SkiaSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record ImageSettings
{
    public float[] ImageMean { get; init; } = [0.5f, 0.5f, 0.5f];
    public float[] ImageStd { get; init; } = [0.5f, 0.5f, 0.5f];
    public bool DoNormalize { get; init; } = true;
    public bool DoRescale { get; init; } = true;
    public bool Offset { get; init; }
    public float RescaleFactor { get; init; } = 1f / 255;
    public double? CropPct { get; init; }
    [JsonPropertyName("do_center_crop")] public bool? CenterCrop { get; init; }
    [JsonIgnore] public bool DoCenterCrop { get => CenterCrop == true; init => CenterCrop = value; }
    public bool DoResize { get; init; } = true;
    public bool ResizeShortEdge { get; init; }
    // Trusted pipelines may fix both output edges. Crop the resized pixels before
    // allocating the float tensor, including for non-square reference frames.
    [JsonIgnore] public bool ResizeToFill { get; init; }
    [JsonIgnore] public bool RoundCenter { get; init; }
    public JsonElement Size { get; init; }
    public JsonElement CropSize { get; init; }
    public int Resample { get; init; } = 3;
    public int? SizeDivisor { get; init; }
    public bool KeepAspectRatio { get; init; }
    public int? EnsureMultipleOf { get; init; }
    public int Dimension(string field, int fallback) => Dimension(Size, field, fallback);
    public int CropDimension(string field, int fallback) => Dimension(CropSize, field, fallback);
    private static int Dimension(JsonElement source, string field, int fallback) => source.ValueKind switch
    {
        JsonValueKind.Number => source.GetInt32(),
        JsonValueKind.Object when source.TryGetProperty(field, out var value) => value.GetInt32(),
        _ => fallback
    };
}

internal sealed class ImageProcessor(StageContext stage, ImageSettings? settings = null)
{
    internal ImageSettings Settings { get; } = settings ?? Configuration.ReadOrDefault<ImageSettings>(stage.Model, "preprocessor_config.json");
    internal int OriginalWidth { get; private set; }
    internal int OriginalHeight { get; private set; }

    internal Tensor Load(int target, bool keepRatio = false, int? targetHeight = null)
    {
        using var stream = File.OpenRead(Path.Combine(stage.Directory, "input.image"));
        return Read(stream, target, keepRatio, targetHeight);
    }

    internal Tensor Read(Stream stream, int target, bool keepRatio = false, int? targetHeight = null)
    {
        using var image = Decode(stream);
        return Process(image, target, keepRatio, targetHeight);
    }

    internal SKBitmap Decode(Stream stream)
    {
        using var codec = SKCodec.Create(stream) ?? throw new InvalidDataException("Unsupported image data.");
        var info = codec.Info;
        if (info.Width < 1 || info.Height < 1 || (long)info.Width * info.Height > stage.Limits.SourcePixels)
            throw new InvalidDataException("Image exceeds MaxImagePixels.");
        OriginalWidth = info.Width;
        OriginalHeight = info.Height;
        var rgba = new SKImageInfo(info.Width, info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var image = new SKBitmap(rgba);
        if (codec.GetPixels(rgba, image.GetPixels()) == SKCodecResult.Success) return image;
        image.Dispose();
        throw new InvalidDataException("Corrupt image.");
    }

    private (int Width, int Height) DepthResolution(int width, int height, int target)
    {
        int step = Settings.EnsureMultipleOf ?? 1;
        double horizontal = (double)Settings.Dimension("width", target) / width;
        double vertical = (double)Settings.Dimension("height", target) / height;
        if (Settings.KeepAspectRatio)
            horizontal = vertical = Math.Abs(1 - horizontal) < Math.Abs(1 - vertical) ? horizontal : vertical;
        int budget = Math.Min(stage.Limits.DepthInputPixels, stage.Limits.MaxImagePixels);
        int Fit(double size) => checked((int)Math.Max(1, Math.Round(size / step)) * step);
        int w = Fit(width * horizontal), h = Fit(height * vertical);
        if ((long)w * h <= budget) return (w, h);
        // Keep the aspect ratio and quantize both axes to whole image patches.
        double scale = Math.Sqrt(budget / ((double)w * h));
        int Down(double size) => checked((int)Math.Max(1, Math.Floor(size * scale / step)) * step);
        w = Down(w);
        h = Down(h);
        if ((long)w * h > budget) throw new InvalidDataException("A patch row exceeds DepthInputPixels.");
        return (w, h);
    }

    internal Tensor Process(SKBitmap image, int target, bool keepRatio = false, int? targetHeight = null,
        int? padMinimum = null)
    {
        using var scope = NewDisposeScope();
        int width = target, height = targetHeight ?? target;
        if (Settings.EnsureMultipleOf is > 0 && stage.Task == "depth-estimation")
            (width, height) = DepthResolution(image.Width, image.Height, target);
        else if (keepRatio || Settings.DoCenterCrop)
        {
            int shortest = Settings.Dimension("shortest_edge", target);
            if (Settings.CropPct is > 0 and < 1 && Settings.DoCenterCrop)
                shortest = checked((int)(shortest / Settings.CropPct.Value));
            double scale = Settings.ResizeToFill ? Math.Max((double)width / image.Width, (double)height / image.Height)
                : Settings.ResizeShortEdge
                ? Math.Max((double)shortest / image.Width,
                    Math.Floor(height / (Settings.CropPct ?? 1)) / image.Height)
                : (double)shortest / Math.Min(image.Height, image.Width);
            if (keepRatio)
            {
                int longest = Settings.Dimension("longest_edge", (int)Math.Round(shortest * 1333d / 800));
                scale = Math.Min(scale, (double)longest / Math.Max(image.Height, image.Width));
            }
            int step = Math.Max(1, Settings.SizeDivisor ?? 1);
            // A shortest-edge center crop uses the integer quotient for the long edge.
            // Rounding up can move the crop by one pixel even when the target is odd.
            bool shortestCrop = !keepRatio && !Settings.ResizeShortEdge && Settings.Size.ValueKind == JsonValueKind.Object &&
                Settings.Size.TryGetProperty("shortest_edge", out _);
            int Resize(int size)
            {
                int edge = shortestCrop
                    ? checked((int)((long)size * shortest / Math.Min(image.Height, image.Width)))
                    : checked((int)(Settings.ResizeShortEdge ? Math.Floor(size * scale + 1e-9) : Math.Round(size * scale)));
                return Math.Max(step, edge / step * step);
            }
            width = Resize(image.Width);
            height = Resize(image.Height);
        }
        if (width <= 0 || height <= 0 || Math.Max(width, height) > stage.Limits.MaxImageSide ||
            (long)width * height > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Model input resolution exceeds image policy.");
        int contentWidth = width, contentHeight = height;
        if (padMinimum is { } minimum)
        {
            double scale = Math.Min((double)width / image.Width, (double)height / image.Height);
            if ((long)image.Width * image.Height >= minimum) scale = Math.Min(1, scale);
            contentWidth = Math.Clamp((int)(scale * image.Width), 1, width);
            contentHeight = Math.Clamp((int)(scale * image.Height), 1, height);
        }
        var info = new SKImageInfo(contentWidth, contentHeight, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var filtered = contentWidth == image.Width && contentHeight == image.Height ? null :
            ImageResampler.Resize(image, info, Settings.Resample, stage.Cancellation);
        var resized = filtered ?? image;
        int w = Settings.DoCenterCrop ? Math.Min(target, width) : width;
        int h = Settings.DoCenterCrop ? Math.Min(targetHeight ?? target, height) : height;
        var result = empty(1, 3, h, w, ScalarType.Float32);
        var data = MemoryMarshal.Cast<byte, float>(result.bytes);
        var pixels = resized.GetPixelSpan();
        bool round = Settings.ResizeShortEdge || Settings.RoundCenter;
        int top = round ? (int)Math.Round((height - h) / 2d) : (height - h) / 2;
        int left = round ? (int)Math.Round((width - w) / 2d) : (width - w) / 2;
        for (int c = 0; c < 3; c++)
        {
            float factor = Settings.DoRescale ? Settings.RescaleFactor : 1;
            float mean = Settings.DoNormalize ? Settings.ImageMean[c] : 0;
            if (Settings.DoRescale && Settings.Offset) mean += 1;
            float std = Settings.DoNormalize ? Settings.ImageStd[c] : 1;
            int destination = c * h * w;
            // Padding represents black input pixels before rescaling and normalization.
            if (contentWidth < w || contentHeight < h) data.Slice(destination, h * w).Fill(-mean / std);
            for (int y = 0; y < Math.Min(h, contentHeight); y++)
            {
                int source = (y + top) * resized.RowBytes + 4 * left + c;
                for (int x = 0; x < Math.Min(w, contentWidth); x++, source += 4)
                    data[destination + x] = (pixels[source] * factor - mean) / std;
                destination += w;
            }
        }
        return result.MoveToOuterDisposeScope();
    }
}
