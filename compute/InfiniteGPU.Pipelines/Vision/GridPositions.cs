using System.Numerics;
using System.Runtime.InteropServices;
using Tensor = TorchSharp.torch.Tensor;
using ScalarType = TorchSharp.torch.ScalarType;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Resample a learned square position table directly into the patch rows. The
/// separable triangle filters widen on downsampling and never materialize an N×N matrix.</summary>
internal static class GridPositions
{
    private readonly record struct Kernel(int First, float[] Weights);

    internal static void Add(Tensor target, Tensor positions, int side, int height, int width, CancellationToken ct)
    {
        if (height <= 0 || width <= 0 || side <= 0 || target.dtype != ScalarType.Float32 ||
            positions.dtype != ScalarType.Float32 || !target.is_contiguous() || !positions.is_contiguous() ||
            !target.is_cpu() || !positions.is_cpu() || target.shape is not [var rows, var channels] ||
            rows != (long)height * width || positions.shape is not [var count, var features] ||
            count != (long)side * side || features != channels)
            throw new InvalidDataException("Invalid patch position grid.");
        if (height == side && width == side)
        {
            target.add_(positions);
            return;
        }
        int stride = checked((int)channels);
        var horizontal = Weights(side, width);
        var vertical = width == height ? horizontal : Weights(side, height);
        var source = MemoryMarshal.Cast<byte, float>(positions.bytes);
        var destination = MemoryMarshal.Cast<byte, float>(target.bytes);
        for (int y = 0; y < height; ++y)
        {
            ct.ThrowIfCancellationRequested();
            var sy = vertical[y];
            for (int x = 0; x < width; ++x)
            {
                var sx = horizontal[x];
                var values = destination.Slice(checked((y * width + x) * stride), stride);
                for (int j = 0; j < sy.Weights.Length; ++j)
                {
                    int start = checked(((sy.First + j) * side + sx.First) * stride);
                    for (int i = 0; i < sx.Weights.Length; ++i)
                    {
                        float factor = sx.Weights[i] * sy.Weights[j];
                        Accumulate(values, source.Slice(start + i * stride, stride), factor);
                    }
                }
            }
        }
    }

    private static void Accumulate(Span<float> target, ReadOnlySpan<float> values, float factor)
    {
        int i = 0;
        var weight = new Vector<float>(factor);
        for (; i <= target.Length - Vector<float>.Count; i += Vector<float>.Count)
            Vector.MultiplyAddEstimate(new Vector<float>(values[i..]), weight, new Vector<float>(target[i..])).CopyTo(target[i..]);
        for (; i < target.Length; ++i) target[i] += factor * values[i];
    }

    private static Kernel[] Weights(int source, int length)
    {
        var result = new Kernel[length];
        float scale = (float)source / length, radius = Math.Max(1f, scale);
        for (int i = 0; i < length; ++i)
        {
            float center = (i + .5f) * scale - .5f;
            int first = Math.Max(0, (int)MathF.Floor(center - radius) + 1);
            int end = Math.Min(source, (int)MathF.Ceiling(center + radius));
            var values = new float[end - first];
            float sum = 0;
            for (int p = first; p < end; p++)
                sum += values[p - first] = Math.Max(0, 1 - Math.Abs(p - center) / radius);
            for (int p = 0; p < values.Length; p++) values[p] /= sum;
            result[i] = new(first, values);
        }
        return result;
    }
}
