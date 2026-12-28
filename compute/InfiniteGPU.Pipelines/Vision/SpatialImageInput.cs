using System.Runtime.InteropServices;
using InfiniteGPU.Media;
using SkiaSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal static class SpatialImageInput
{
    internal static Tensor Normalize(SKBitmap image, int width, int height, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var result = empty(1, 4, height, width, ScalarType.Float32);
        ImageSamples.Normalize(ImageResampler.Pixels(image), width, height,
            MemoryMarshal.Cast<byte, float>(result.bytes), ct);
        return result.MoveToOuterDisposeScope();
    }

    internal static Tensor Rgb(SKBitmap image, int side, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var result = empty(1, 3, side, side, ScalarType.Float32);
        ImageSamples.Rgb(ImageResampler.Pixels(image), side, MemoryMarshal.Cast<byte, float>(result.bytes), ct);
        return result.MoveToOuterDisposeScope();
    }
}
