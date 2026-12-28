using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class ResizeGradientProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        long[] shape = kind.SpatialRank switch
        {
            1 => [1, side, side / 2],
            2 => [1, 1, side / 2, side / 2],
            3 => [1, 1, 2, side / 4, side / 4],
            _ => throw new InvalidDataException("Invalid resize probe rank.")
        };
        bool align = kind.Sampling == ResizeSampling.LinearAligned;
        long[] size = [1, shape[1], .. shape.Skip(2).Select(n => 2 * n - (align ? 1 : 0))];
        ResizeOperation resize = kind.Sampling == ResizeSampling.Nearest
            ? new NearestResize(shape.Length, size, true) : new LinearResize(shape.Length, size, true, align);
        var op = new ResizeAdjoint(resize, shape);
        return new([new(ScalarType.Float32, size)], [new(op, [0])], [1], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion region, int seed)
    {
        var op = (ResizeAdjoint)region.Steps[0].Operation;
        var data = new byte[region.Values[0].Bytes];
        var gradient = MemoryMarshal.Cast<byte, float>(data);
        var result = new byte[region.Values[1].Bytes];
        var output = MemoryMarshal.Cast<byte, float>(result);
        // Independent reference by distributing each cotangent to its
        // 1, 2, 4 or 8 input neighbours, including clamped edge coordinates.
        Span<int> indices = stackalloc int[8];
        Span<float> weights = stackalloc float[8];
        for (int i = 0; i < gradient.Length; ++i)
        {
            gradient[i] = ((seed + i * 7) % 31 - 15) * .125f;
            int remaining = i, stride = 1, taps = 1;
            indices[0] = 0;
            weights[0] = gradient[i];
            for (int axis = op.Forward.Rank - 1; axis >= 2; --axis)
            {
                int extent = (int)op.OutputShape[axis];
                int size = (int)op.InputShape[axis];
                int target = remaining % extent;
                remaining /= extent;
                int lower = target / 2;
                float fraction = op.Nearest ? 0f : op.Forward.Sampling == ResizeSampling.LinearAligned
                    ? (target % 2) * .5f : (target % 2 == 0 ? -.25f : .25f);
                if (fraction < 0f) { --lower; fraction += 1f; }
                for (int j = 0; j < taps; ++j)
                {
                    if (!op.Nearest)
                    {
                        indices[j + taps] = indices[j] + Math.Min(lower + 1, size - 1) * stride;
                        weights[j + taps] = fraction * weights[j];
                    }
                    indices[j] += Math.Max(0, lower) * stride;
                    weights[j] *= 1f - fraction;
                }
                if (!op.Nearest) taps *= 2;
                stride *= size;
            }
            for (int j = 0; j < taps; ++j)
                output[indices[j] + remaining * stride] += weights[j];
        }
        return ([data], result);
    }
}
