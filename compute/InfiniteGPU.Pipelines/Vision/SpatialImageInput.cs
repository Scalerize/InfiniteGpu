using System.Numerics;
using System.Runtime.InteropServices;
using SkiaSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal static partial class SpatialImageInput
{
    private static readonly Vector4 Mean = new(.485f, .456f, .406f, 0);
    private static readonly Vector4 StandardDeviation = new(.229f, .224f, .225f, 1);

    // Sample the premultiplied source directly into the target tensor. This bounds float storage
    // by the encoder grid even for a very high resolution source with transparent margins.
    internal static Tensor Normalize(SKBitmap image, int width, int height, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int area = checked(width * height);
        var result = empty(1, 4, height, width, ScalarType.Float32);
        var output = MemoryMarshal.Cast<byte, float>(result.bytes);
        var source = image.GetPixelSpan();
        var horizontal = new Sample[width];
        for (int x = 0; x < width; ++x) horizontal[x] = Position(x, image.Width, width, 4);
        for (int y = 0; y < height; ++y)
        {
            ct.ThrowIfCancellationRequested();
            var row = Position(y, image.Height, height, image.RowBytes);
            int at = y * width;
            foreach (var column in horizontal)
            {
                var top = Read(source, row.First, column);
                var pixel = row.Weight == 0 ? top : Vector4.Lerp(top, Read(source, row.Second, column), row.Weight);
                var normalized = (pixel - Mean) / StandardDeviation;
                output[at] = normalized.X;
                output[area + at] = normalized.Y;
                output[area * 2 + at] = normalized.Z;
                output[area * 3 + at] = normalized.W;
                at++;
            }
        }
        return result.MoveToOuterDisposeScope();
    }

    private readonly record struct Sample(int First, int Second, float Weight);

    private static Sample Position(int i, int source, int target, int stride)
    {
        float point = Math.Clamp((i + .5f) * ((float)source / target) - .5f, 0, source - 1);
        int first = (int)point;
        return new(first * stride, Math.Min(source - 1, first + 1) * stride, point - first);
    }

    private static Vector4 Read(ReadOnlySpan<byte> source, int row, Sample column)
    {
        var pixel = Premultiply(source, row + column.First);
        return column.Weight == 0 ? pixel :
            Vector4.Lerp(pixel, Premultiply(source, row + column.Second), column.Weight);
    }

    private static Vector4 Premultiply(ReadOnlySpan<byte> source, int offset)
    {
        var pixel = new Vector4(source[offset], source[offset + 1], source[offset + 2], source[offset + 3]) / 255f;
        return pixel * new Vector4(pixel.W, pixel.W, pixel.W, 1);
    }
}
