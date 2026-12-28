using InfiniteGPU.Media;
using SkiaSharp;

namespace InfiniteGPU.Pipelines.Vision;

internal static class ImageResampler
{
    internal static RgbaImage Pixels(SKBitmap image)
    {
        if (image.ColorType != SKColorType.Rgba8888)
            throw new InvalidDataException("Expected an RGBA8888 frame.");
        return new(image.GetPixelSpan(), image.Width, image.Height, image.RowBytes);
    }

    internal static SKBitmap Resize(SKBitmap source, SKImageInfo target, int method, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (method == 0) return source.Resize(target, new SKSamplingOptions(SKFilterMode.Nearest))
            ?? throw new InvalidDataException("Cannot resize image.");
        var result = new SKBitmap(target);
        try
        {
            ImageFilters.Resize(Pixels(source), target.Width, target.Height, method, result.GetPixelSpan(), ct);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}
