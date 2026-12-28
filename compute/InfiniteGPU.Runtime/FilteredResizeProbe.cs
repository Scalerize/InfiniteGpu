using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class FilteredResizeProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        int expanded = kind.Sampling == ResizeSampling.BicubicAligned ? 3 : 4;
        int original = kind.ShrinkingFilter ? expanded : 2;
        int resized = kind.ShrinkingFilter ? 2 : expanded;
        long[] source = [1, side, original, original], destination = [1, side, resized, resized];
        var filter = new FilteredResize(kind.Sampling, source, [resized, resized]);
        bool gradient = kind.Operation == OperationKind.ResizeGradient;
        PortableOperation op = gradient ? new ResizeAdjoint(filter, source) : filter;
        return new([new(ScalarType.Float32, gradient ? destination : source)], [new(op, [0])], [1], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion region, ProbeKind kind, int seed)
    {
        // Explicit 1-D interpolation matrices for the calibration grids, independent of the emitter.
        float[,] rows = (kind.Sampling, kind.ShrinkingFilter) switch
        {
            (ResizeSampling.BicubicAligned, false) => new float[,] { { 1, 0 }, { .5f, .5f }, { 0, 1 } },
            (ResizeSampling.BicubicAligned, true) => new float[,] { { 1, 0, 0 }, { 0, 0, 1 } },
            (ResizeSampling.BicubicHalfPixel, false) => new float[,] {
                { 283f/256, -27f/256 }, { 99f/128, 29f/128 }, { 29f/128, 99f/128 }, { -27f/256, 283f/256 } },
            (ResizeSampling.BicubicHalfPixel, true) => new float[,] {
                { .5f, 19f/32, -3f/32, 0 }, { 0, -3f/32, 19f/32, .5f } },
            (ResizeSampling.AntialiasBilinear, false) => new float[,] {
                { 1, 0 }, { .75f, .25f }, { .25f, .75f }, { 0, 1 } },
            (ResizeSampling.AntialiasBilinear, true) => new float[,] {
                { 3f/7, 3f/7, 1f/7, 0 }, { 0, 1f/7, 3f/7, 3f/7 } },
            (ResizeSampling.AntialiasBicubic, false) => new float[,] {
                { 37f/34, -3f/34 }, { 111f/140, 29f/140 }, { 29f/140, 111f/140 }, { -3f/34, 37f/34 } },
            (ResizeSampling.AntialiasBicubic, true) => new float[,] {
                { 111f/242, 111f/242, 29f/242, -9f/242 }, { -9f/242, 29f/242, 111f/242, 111f/242 } },
            _ => throw new InvalidDataException("Unknown image filter.")
        };
        bool reverse = kind.Operation == OperationKind.ResizeGradient;
        int input = rows.GetLength(reverse ? 0 : 1), output = rows.GetLength(reverse ? 1 : 0);
        float Weight(int to, int from) => reverse ? rows[from, to] : rows[to, from];
        byte[] image = new byte[region.Values[0].Bytes], result = new byte[region.Values[1].Bytes];
        var x = MemoryMarshal.Cast<byte, float>(image);
        var y = MemoryMarshal.Cast<byte, float>(result);
        for (int i = 0; i < x.Length; ++i) x[i] = ((seed + i * 7) % 31 - 15) * .125f;
        for (int i = 0; i < y.Length; ++i)
        {
            int channel = i / (output * output);
            double sum = 0;
            for (int v = 0; v < input; ++v)
                for (int u = 0; u < input; ++u)
                    sum += (double)Weight(i / output % output, v) * Weight(i % output, u) * x[(channel * input + v) * input + u];
            y[i] = (float)sum;
        }
        return ([image], result);
    }
}
