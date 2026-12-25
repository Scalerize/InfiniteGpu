using InfiniteGPU.Pipelines.Runtime;
using SkiaSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal static class RasterOutput
{
    internal static PipelineReply Grayscale(StageContext stage, Tensor map, int height, int width)
    {
        using var scope = NewDisposeScope();
        if (map.numel() != (long)width * height || !isfinite(map).all().item<bool>())
            throw new InvalidDataException("Invalid image prediction.");
        var low = map.min();
        var span = (map.max() - low).clamp_min(1e-12);
        map.sub_(low).div_(span).mul_(255).round_();
        var gray = map.to_type(ScalarType.Byte).contiguous();
        using var raster = new SKBitmap(new SKImageInfo(width, height, SKColorType.Gray8, SKAlphaType.Opaque));
        var target = raster.GetPixelSpan();
        var source = gray.bytes;
        for (int y = 0; y < height; ++y)
            source.Slice(y * width, width).CopyTo(target.Slice(y * raster.RowBytes, width));
        return Save(stage, raster);
    }

    internal static PipelineReply Save(StageContext stage, SKBitmap raster)
    {
        using var png = raster.Encode(SKEncodedImageFormat.Png, 100);
        if (png.Size <= 0 || png.Size > (long)stage.Limits.MaxOutputMiB << 20)
            throw new InvalidDataException("Image exceeds MaxOutputMiB.");
        using var file = File.Create(stage.OutputPath);
        png.SaveTo(file);
        return new(Format: "png", InputUnits: 1, OutputUnits: 1);
    }
}
