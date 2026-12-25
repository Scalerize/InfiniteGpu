using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

public sealed partial class ChannelMatrixRows
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void FinishGroup(ReadOnlySpan<float> accumulated, ReadOnlySpan<float> scales, Span<float> output)
    {
        int i = 0;
        for (; i <= output.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            var result = Vector.MultiplyAddEstimate(new Vector<float>(accumulated[i..]), new Vector<float>(scales[i..]),
                new Vector<float>(output[i..]));
            result.CopyTo(output[i..]);
        }
        for (; i < output.Length; i++) output[i] += accumulated[i] * scales[i];
    }

    // GEMM stores the four even-numbered channels before the four odd ones.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AwqOffset(int column) => (column & ~7) | ((column & 1) << 2) | ((column & 7) >> 1);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DecodeAwq(ReadOnlySpan<uint> words, ReadOnlySpan<float> scales,
        ReadOnlySpan<float> zeros, Span<float> output, float factor)
    {
        if (Avx2.IsSupported)
        {
            var shifts = Vector256.Create(0u, 16, 4, 20, 8, 24, 12, 28);
            var mask = Vector256.Create(15u);
            var x = Vector256.Create(factor);
            for (int i = 0; i < words.Length; i++)
            {
                var codes = Avx2.ShiftRightLogicalVariable(Vector256.Create(words[i]), shifts) & mask;
                int start = i * 8;
                var values = Avx.ConvertToVector256Single(codes.AsInt32()) - Vector256.Create(zeros[start..]);
                var result = scales.IsEmpty
                    ? Vector256.MultiplyAddEstimate(values, x, Vector256.Create(output[start..]))
                    : values * Vector256.Create(scales[start..]);
                result.CopyTo(output[start..]);
            }
        }
        else
        {
            for (int j = 0; j < output.Length; j++)
            {
                int shift = 4 * (AwqOffset(j) & 7);
                float value = ((words[j / 8] >> shift) & 15) - zeros[j];
                output[j] = scales.IsEmpty ? output[j] + value * factor : value * scales[j];
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DecodeGptq(ReadOnlySpan<uint> words, int shift, int bits, ReadOnlySpan<float> scales,
        ReadOnlySpan<float> zeros, Span<float> output, float factor)
    {
        int width = output.Length;
        uint mask = (1u << bits) - 1;
        bool carry = shift + bits > 32;
        int j = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var masks = new Vector<uint>(mask);
            var x = new Vector<float>(factor);
            for (; j <= width - Vector<uint>.Count; j += Vector<uint>.Count)
            {
                var codes = new Vector<uint>(words[j..]) >> shift;
                if (carry) codes |= new Vector<uint>(words[(j + width)..]) << (32 - shift);
                var values = Vector.ConvertToSingle(Vector.AsVectorInt32(codes & masks)) - new Vector<float>(zeros[j..]);
                var result = scales.IsEmpty
                    ? Vector.MultiplyAddEstimate(values, x, new Vector<float>(output[j..]))
                    : values * new Vector<float>(scales[j..]);
                result.CopyTo(output[j..]);
            }
        }
        for (; j < width; j++)
        {
            uint code = words[j] >> shift;
            if (carry) code |= words[j + width] << (32 - shift);
            float value = (code & mask) - zeros[j];
            output[j] = scales.IsEmpty ? output[j] + value * factor : value * scales[j];
        }
    }
}
