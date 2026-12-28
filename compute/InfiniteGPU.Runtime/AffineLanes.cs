using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace InfiniteGPU.Runtime;

/// <summary>Elementwise forward or explicit input gradient. Keep the two
/// rounding orders distinct, especially on ties with an odd zero point.</summary>
internal static class AffineLanes
{
    internal static void Apply(ReadOnlySpan<float> input, ReadOnlySpan<float> gradient, Span<float> output,
        float scale, int zero, int min, int max, CancellationToken token)
    {
        bool backward = !gradient.IsEmpty;
        float inverse = 1f / scale;
        int n = 0;
        if (Vector512.IsHardwareAccelerated && input.Length >= Vector512<float>.Count)
        {
            var x = MemoryMarshal.Cast<float, Vector512<float>>(input);
            var dy = MemoryMarshal.Cast<float, Vector512<float>>(gradient);
            var y = MemoryMarshal.Cast<float, Vector512<float>>(output);
            var bias = Vector512.Create((float)zero);
            var lower = Vector512.Create((float)min);
            var upper = Vector512.Create((float)max);
            for (int i = 0; i < x.Length; ++i)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                var v = x[i];
                if (!Vector512.LessThanOrEqualAll(Vector512.Abs(v), Vector512.Create(float.MaxValue))) throw Invalid();
                if (backward)
                {
                    var q = Vector512.Round(v * inverse + bias);
                    y[i] = Vector512.ConditionalSelect(Vector512.GreaterThanOrEqual(q, lower) &
                        Vector512.LessThanOrEqual(q, upper), dy[i], Vector512<float>.Zero);
                }
                else
                {
                    var q = Vector512.Round(v * inverse) + bias;
                    y[i] = (Vector512.Min(Vector512.Max(lower, q), upper) - bias) * scale;
                }
            }
            n = x.Length * Vector512<float>.Count;
        }
        if (Vector.IsHardwareAccelerated && input.Length - n >= Vector<float>.Count)
        {
            var x = MemoryMarshal.Cast<float, Vector<float>>(input[n..]);
            var dy = MemoryMarshal.Cast<float, Vector<float>>(backward ? gradient[n..] : default);
            var y = MemoryMarshal.Cast<float, Vector<float>>(output[n..]);
            var bias = new Vector<float>(zero);
            var lower = new Vector<float>(min);
            var upper = new Vector<float>(max);
            for (int i = 0; i < x.Length; ++i)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                var v = x[i];
                if (!Vector.LessThanOrEqualAll(Vector.Abs(v), new Vector<float>(float.MaxValue))) throw Invalid();
                if (backward)
                {
                    var q = Vector.Round(v * inverse + bias);
                    y[i] = Vector.ConditionalSelect(Vector.GreaterThanOrEqual(q, lower) &
                        Vector.LessThanOrEqual(q, upper), dy[i], Vector<float>.Zero);
                }
                else
                {
                    var q = Vector.Round(v * inverse) + bias;
                    y[i] = (Vector.Min(Vector.Max(lower, q), upper) - bias) * scale;
                }
            }
            n += x.Length * Vector<float>.Count;
        }
        for (; n < input.Length; ++n)
        {
            if ((n & 4095) == 0) token.ThrowIfCancellationRequested();
            float v = input[n];
            if (!float.IsFinite(v)) throw Invalid();
            float q = backward ? MathF.Round(zero + v * inverse) : MathF.Round(v * inverse) + zero;
            output[n] = backward ? q < min || q > max ? 0 : gradient[n] : (Math.Clamp(q, min, max) - zero) * scale;
        }
    }

    private static InvalidDataException Invalid() => new("Non-finite affine input.");
}
