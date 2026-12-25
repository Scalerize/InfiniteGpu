using System.Numerics;
using System.Runtime.InteropServices;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Interpolate the learned square table at the aligned corners of a rectangular grid.
/// Rows are written in merge-block order without building four copies of the position matrix.</summary>
internal static class GridInterpolation
{
    internal static void Add(Tensor target, Tensor positions, int side, int height, int width, int merge,
        CancellationToken ct)
    {
        if (side < 1 || height < 1 || width < 1 || merge < 1 || height % merge != 0 || width % merge != 0 ||
            !target.is_cpu() || target.dtype != ScalarType.Float32 || !target.is_contiguous() ||
            !positions.is_cpu() || positions.dtype != ScalarType.Float32 || !positions.is_contiguous() ||
            target.shape is not [var rows, var channels] || rows != (long)height * width ||
            positions.shape is not [var area, var dim] || area != (long)side * side || channels != dim)
            throw new InvalidDataException("Invalid grid interpolation table.");

        var output = MemoryMarshal.Cast<byte, float>(target.bytes);
        var table = MemoryMarshal.Cast<byte, float>(positions.bytes);
        int size = checked((int)channels);
        var x = Axis(side, width);
        var y = Axis(side, height);
        int index = 0;
        for (int by = 0; by < height; by += merge)
        {
            ct.ThrowIfCancellationRequested();
            for (int bx = 0; bx < width; bx += merge)
            for (int row = by; row < by + merge; row++)
            for (int col = bx; col < bx + merge; col++)
            {
                var (y0, y1, v) = y[row];
                var (x0, x1, u) = x[col];
                var destination = output.Slice(index, size);
                Blend(destination, table.Slice((y0 * side + x0) * size, size),
                    table.Slice((y0 * side + x1) * size, size), table.Slice((y1 * side + x0) * size, size),
                    table.Slice((y1 * side + x1) * size, size), u, v);
                index += size;
            }
        }
    }

    private static (int Left, int Right, float Fraction)[] Axis(int side, int length)
    {
        var result = new (int, int, float)[length];
        for (int i = 0; i < length; i++)
        {
            float source = (float)i * (side - 1) / Math.Max(1, length - 1);
            int first = Math.Min((int)source, side - 1);
            result[i] = (first, Math.Min(first + 1, side - 1), source - first);
        }
        return result;
    }

    private static void Blend(Span<float> output, ReadOnlySpan<float> a, ReadOnlySpan<float> b, ReadOnlySpan<float> c,
        ReadOnlySpan<float> d, float u, float v)
    {
        float w0 = (1 - u) * (1 - v), w1 = u * (1 - v), w2 = (1 - u) * v, w3 = u * v;
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            for (; i <= output.Length - Vector<float>.Count; i += Vector<float>.Count)
            {
                var upper = new Vector<float>(a[i..]) * w0 + new Vector<float>(b[i..]) * w1;
                var lower = new Vector<float>(c[i..]) * w2 + new Vector<float>(d[i..]) * w3;
                (new Vector<float>(output[i..]) + (upper + lower)).CopyTo(output[i..]);
            }
        }
        for (; i < output.Length; i++)
            output[i] += (a[i] * w0 + b[i] * w1) + (c[i] * w2 + d[i] * w3);
    }
}
