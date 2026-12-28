using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;

namespace InfiniteGPU.Runtime;

/// <summary>FP32 functions for which a rounded intermediate close to one would lose the entire result.</summary>
internal static class CpuStableMath
{
    internal static void Run(ReadOnlySpan<float> input, Span<float> output, bool logarithm)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            ref float src = ref MemoryMarshal.GetReference(input);
            ref float dst = ref MemoryMarshal.GetReference(output);
            // The BCL splits 512 bits into two 256- or four 128-bit vectors on narrower targets.
            // Read a complete block before writing anything, including when input aliases output.
            for (; i <= input.Length - Vector512<float>.Count; i += Vector512<float>.Count)
            {
                var x = Vector512.LoadUnsafe(ref src, (nuint)i);
                var result = logarithm ? LogOnePlus(x) : ExpMinusOne(x);
                result.StoreUnsafe(ref dst, (nuint)i);
            }
        }
        for (; i < input.Length; ++i)
        {
            float x = input[i];
            output[i] = MathF.Abs(x) < 1e-8f ? x :
                logarithm ? (float)Math.Log(1d + x) : (float)(Math.Exp(x) - 1d);
        }
    }

    internal static void Hyperbolic(ReadOnlySpan<float> input, Span<float> output, bool tangent)
    {
        int i = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            ref float src = ref MemoryMarshal.GetReference(input);
            ref float dst = ref MemoryMarshal.GetReference(output);
            for (; i <= input.Length - Vector512<float>.Count; i += Vector512<float>.Count)
            {
                var x = Vector512.LoadUnsafe(ref src, (nuint)i);
                var a = Vector512.Abs(x);
                Vector512<float> value;
                if (tangent)
                {
                    // -expm1(-2|x|) / (2 + expm1(-2|x|)) remains finite at infinity.
                    var delta = ExpMinusOne(-2f * a);
                    value = -delta / (Vector512.Create(2f) + delta);
                }
                else if (Vector512.GreaterThanAny(a, Vector512.Create(88f)))
                {
                    // exp would overflow a little before sinh. Use the scalar intrinsic
                    // for this exceptional block, preserving the original in-place input.
                    for (int j = 0; j < Vector512<float>.Count; ++j) output[i + j] = MathF.Sinh(x[j]);
                    continue;
                }
                else
                {
                    var delta = ExpMinusOne(a);
                    value = delta * (Vector512.Create(0.5f) + Vector512.Create(0.5f) / (delta + Vector512<float>.One));
                }
                Vector512.CopySign(value, x).StoreUnsafe(ref dst, (nuint)i);
            }
        }
        for (; i < input.Length; ++i)
            output[i] = tangent ? MathF.Tanh(input[i]) : MathF.Sinh(input[i]);
    }

    private static Vector512<float> LogOnePlus(Vector512<float> x)
    {
        var one = Vector512<float>.One;
        var y = one + x;
        var value = Vector512.Log(y);
        // Recover the rounding error of 1 + x. Preserve log(0), negative arguments,
        // positive infinity, and the sign of a vanishingly small x.
        var normal = Vector512.GreaterThan(y, Vector512<float>.Zero) & Vector512.IsFinite(y);
        var accurate = value - ((y - one) - x) / y;
        var corrected = Vector512.ConditionalSelect(normal, accurate, value);
        return Vector512.ConditionalSelect(Vector512.Equals(y, one), x, corrected);
    }

    private static Vector512<float> ExpMinusOne(Vector512<float> x)
    {
        var magnitude = Vector512.Abs(x);
        const float radius = 0.25f;
        if (Vector512.GreaterThanAll(magnitude, Vector512.Create(radius)))
            return Vector512.Exp(x) - Vector512<float>.One;

        // Through degree eight on [-1/4, 1/4] the relative truncation error is < 1e-9.
        var p = Vector512.Create(1f / 40320f);
        p = Vector512.MultiplyAddEstimate(x, p, Vector512.Create(1f / 5040f));
        p = Vector512.MultiplyAddEstimate(x, p, Vector512.Create(1f / 720f));
        p = Vector512.MultiplyAddEstimate(x, p, Vector512.Create(1f / 120f));
        p = Vector512.MultiplyAddEstimate(x, p, Vector512.Create(1f / 24f));
        p = Vector512.MultiplyAddEstimate(x, p, Vector512.Create(1f / 6f));
        p = Vector512.MultiplyAddEstimate(x, p, Vector512.Create(0.5f));
        var small = x * Vector512.MultiplyAddEstimate(x, p, Vector512<float>.One);
        if (Vector512.LessThanOrEqualAll(magnitude, Vector512.Create(radius))) return small;
        return Vector512.ConditionalSelect(Vector512.LessThanOrEqual(magnitude, Vector512.Create(radius)),
            small, Vector512.Exp(x) - Vector512<float>.One);
    }
}
