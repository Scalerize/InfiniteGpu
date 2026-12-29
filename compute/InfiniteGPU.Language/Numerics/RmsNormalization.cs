using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>RMS normalization on contiguous CPU features. Accumulate squares in double precision
/// and round the product just once, without allocating squared or normalized activations.</summary>
internal static class RmsNormalization
{
    internal static bool TryForward(Tensor input, Tensor? weight, double epsilon, [NotNullWhen(true)] out Tensor? result)
    {
        result = null;
        if (!Vector.IsHardwareAccelerated || is_grad_enabled() || !Supports(input)) return false;
        int width = checked((int)input.size(-1));
        if (width <= 0 || weight is not null && (!Supports(weight) || weight.numel() != width)) return false;
        var x = MemoryMarshal.Cast<byte, float>(input.bytes);
        ReadOnlySpan<float> scales = weight is null ? default : MemoryMarshal.Cast<byte, float>(weight.bytes);
        result = empty_like(input);
        Compute(x, scales, MemoryMarshal.Cast<byte, float>(result.bytes), width, epsilon);
        return true;
    }

    internal static Tensor? TryStreams(Tensor state, Tensor weight, int hidden, double epsilon)
    {
        if (hidden != 2048 || is_grad_enabled() || !Vector.IsHardwareAccelerated || !Supports(state) ||
            !Supports(weight) || state.ndim != 2 || state.size(0) != 1 || state.size(1) != 4 * hidden ||
            weight.ndim != 1 || weight.size(0) != 4 * hidden) return null;
        var output = empty_like(state);
        Compute(MemoryMarshal.Cast<byte, float>(state.bytes), default,
            MemoryMarshal.Cast<byte, float>(output.bytes), hidden, epsilon);
        return output.mul_(weight);
    }

    private static bool Supports(Tensor x) => x.is_cpu() && x.dtype == ScalarType.Float32 &&
        x.is_contiguous() && x.numel() is > 0 and <= int.MaxValue / sizeof(float);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Compute(ReadOnlySpan<float> input, ReadOnlySpan<float> scale, Span<float> output,
        int width, double epsilon)
    {
        var weights = MemoryMarshal.Cast<float, Vector<float>>(scale);
        for (int start = 0; start < input.Length; start += width)
        {
            var x = input.Slice(start, width);
            var y = output.Slice(start, width);
            var rows = MemoryMarshal.Cast<float, Vector<float>>(x);
            var target = MemoryMarshal.Cast<float, Vector<float>>(y);
            var first = Vector<double>.Zero;
            var second = Vector<double>.Zero;
            foreach (var value in rows)
            {
                Vector.Widen(value, out var a, out var b);
                first = Vector.MultiplyAddEstimate(a, a, first);
                second = Vector.MultiplyAddEstimate(b, b, second);
            }
            double sum = Vector.Sum(first + second);
            int remainder = rows.Length * Vector<float>.Count;
            for (int i = remainder; i < width; ++i) sum += (double)x[i] * x[i];
            double inverse = 1.0 / Math.Sqrt(sum / width + epsilon);
            var factor = new Vector<double>(inverse);
            for (int i = 0; i < rows.Length; ++i)
            {
                Vector.Widen(rows[i], out var a, out var b);
                if (!scale.IsEmpty)
                {
                    Vector.Widen(weights[i], out var left, out var right);
                    a *= left;
                    b *= right;
                }
                target[i] = Vector.Narrow(a * factor, b * factor);
            }
            for (int i = remainder; i < width; ++i)
                y[i] = (float)(x[i] * inverse * (scale.IsEmpty ? 1 : scale[i]));
        }
    }
}
