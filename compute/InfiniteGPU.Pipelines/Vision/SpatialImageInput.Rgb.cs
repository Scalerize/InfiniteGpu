using System.Numerics;
using System.Runtime.InteropServices;
using SkiaSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal static partial class SpatialImageInput
{
    // Bilinear antialiasing in float. Filter directly from the decoded bytes and composite
    // transparency onto neutral grey. There is no full-resolution floating point bitmap.
    internal static Tensor Rgb(SKBitmap image, int side, CancellationToken ct)
    {
        int area = checked(side * side);
        var result = empty(1, 3, side, side, ScalarType.Float32);
        var target = MemoryMarshal.Cast<byte, float>(result.bytes);
        var source = image.GetPixelSpan();
        var horizontal = new Triangle[side];
        var line = new Vector4[side];
        for (int x = 0; x < side; ++x) horizontal[x] = Triangle.At(x, image.Width, side);
        for (int y = 0; y < side; ++y)
        {
            ct.ThrowIfCancellationRequested();
            var vertical = Triangle.At(y, image.Height, side);
            Array.Clear(line);
            for (int row = vertical.Start; row < vertical.End; ++row)
            {
                var pixels = source.Slice(row * image.RowBytes, image.RowBytes);
                float weight = vertical.Weight(row);
                for (int x = 0; x < side; ++x)
                {
                    var kernel = horizontal[x];
                    var sum = Vector4.Zero;
                    for (int k = kernel.Start; k < kernel.End; ++k)
                        sum += kernel.Weight(k) * Premultiply(pixels, 4 * k);
                    line[x] += sum * weight;
                }
            }
            for (int x = 0; x < side; ++x)
            {
                var normalized = (line[x] + new Vector4(.5f * (1 - line[x].W)) - Mean) / StandardDeviation;
                int at = y * side + x;
                target[at] = normalized.X;
                target[area + at] = normalized.Y;
                target[area * 2 + at] = normalized.Z;
            }
        }
        return result;
    }

    private readonly record struct Triangle(int Start, int End, float Centre, float Radius, float Inverse)
    {
        internal float Weight(int i) => MathF.Max(0, Radius - MathF.Abs(i - Centre)) * Inverse;

        internal static Triangle At(int index, int input, int output)
        {
            float scale = (float)input / output;
            float centre = (index + .5f) * scale - .5f;
            float radius = MathF.Max(1, scale);
            int first = Math.Max(0, (int)MathF.Floor(centre - radius) + 1);
            int end = Math.Min(input, (int)MathF.Ceiling(centre + radius));
            float sum = 0;
            for (int i = first; i < end; i++) sum += MathF.Max(0, radius - MathF.Abs(i - centre));
            return new(first, end, centre, radius, 1f / sum);
        }
    }
}
