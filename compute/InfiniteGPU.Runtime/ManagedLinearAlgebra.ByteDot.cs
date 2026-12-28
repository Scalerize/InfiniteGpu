using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    // MatrixLayout bounds K for Int32. ValidateByteColumns proves that even
    // the two largest positive or negative products cannot saturate PMADDUBSW.
    // The activation and weight zero points are corrected outside the dot.
    private static int ByteDot(ReadOnlySpan<byte> activations, ReadOnlySpan<sbyte> weights, int weightSum)
    {
        if (weights.Length != activations.Length) throw Invalid();
        ref byte x = ref MemoryMarshal.GetReference(activations);
        ref sbyte w = ref MemoryMarshal.GetReference(weights);
        int k = weights.Length, i = 0, sum = 0;
        if (AvxVnni.IsSupported && k >= 32)
        {
            var a = Vector256<int>.Zero;
            var b = Vector256<int>.Zero;
            for (; i <= k - 64; i += 64)
            {
                a = AvxVnni.MultiplyWideningAndAdd(a, Vector256.LoadUnsafe(ref x, (nuint)i),
                    Vector256.LoadUnsafe(ref w, (nuint)i));
                b = AvxVnni.MultiplyWideningAndAdd(b, Vector256.LoadUnsafe(ref x, (nuint)(i + 32)),
                    Vector256.LoadUnsafe(ref w, (nuint)(i + 32)));
            }
            if (i <= k - 32)
            {
                a = AvxVnni.MultiplyWideningAndAdd(a, Vector256.LoadUnsafe(ref x, (nuint)i),
                    Vector256.LoadUnsafe(ref w, (nuint)i));
                i += 32;
            }
            sum = Vector256.Sum(a + b);
        }
        else if (Avx512BW.IsSupported && k >= 64)
        {
            var total = Vector512<int>.Zero;
            var ones = Vector512.Create((short)1);
            for (; i <= k - 64; i += 64)
            {
                var pairs = Avx512BW.MultiplyAddAdjacent(Vector512.LoadUnsafe(ref x, (nuint)i),
                    Vector512.LoadUnsafe(ref w, (nuint)i));
                total += Avx512BW.MultiplyAddAdjacent(pairs, ones);
            }
            sum = Vector512.Sum(total);
        }
        if (Avx2.IsSupported && i <= k - 32)
        {
            var total = Vector256<int>.Zero;
            var ones = Vector256.Create((short)1);
            for (; i <= k - 32; i += 32)
            {
                var pairs = Avx2.MultiplyAddAdjacent(Vector256.LoadUnsafe(ref x, (nuint)i),
                    Vector256.LoadUnsafe(ref w, (nuint)i));
                total += Avx2.MultiplyAddAdjacent(pairs, ones);
            }
            sum += Vector256.Sum(total);
        }
        if (Ssse3.IsSupported && i <= k - 16)
        {
            var total = Vector128<int>.Zero;
            var ones = Vector128.Create((short)1);
            for (; i <= k - 16; i += 16)
            {
                var pairs = Ssse3.MultiplyAddAdjacent(Vector128.LoadUnsafe(ref x, (nuint)i),
                    Vector128.LoadUnsafe(ref w, (nuint)i));
                total += Sse2.MultiplyAddAdjacent(pairs, ones);
            }
            sum += Vector128.Sum(total);
        }
        else if (Dp.IsSupported && k >= 16)
        {
            // SDOT takes signed operands. Shift all activations, including
            // the tail, and undo the shift using the validated weight sum.
            var sign = Vector128.Create((byte)128);
            var a = Vector128<int>.Zero;
            var b = Vector128<int>.Zero;
            for (; i <= k - 32; i += 32)
            {
                a = Dp.DotProduct(a, (Vector128.LoadUnsafe(ref x, (nuint)i) ^ sign).AsSByte(),
                    Vector128.LoadUnsafe(ref w, (nuint)i));
                b = Dp.DotProduct(b, (Vector128.LoadUnsafe(ref x, (nuint)(i + 16)) ^ sign).AsSByte(),
                    Vector128.LoadUnsafe(ref w, (nuint)(i + 16)));
            }
            if (i <= k - 16)
            {
                a = Dp.DotProduct(a, (Vector128.LoadUnsafe(ref x, (nuint)i) ^ sign).AsSByte(),
                    Vector128.LoadUnsafe(ref w, (nuint)i));
                i += 16;
            }
            sum = Vector128.Sum(a + b) + 128 * weightSum;
            for (; i < k; ++i) sum += (activations[i] - 128) * weights[i];
            return sum;
        }
        else if (Vector128.IsHardwareAccelerated && i <= k - 16)
        {
            var total = Vector128<int>.Zero;
            for (; i <= k - 16; i += 16)
            {
                var xv = Vector128.LoadUnsafe(ref x, (nuint)i);
                var wv = Vector128.LoadUnsafe(ref w, (nuint)i);
                var lo = Vector128.WidenLower(xv).AsInt16() * Vector128.WidenLower(wv);
                var hi = Vector128.WidenUpper(xv).AsInt16() * Vector128.WidenUpper(wv);
                total += Vector128.WidenLower(lo) + Vector128.WidenUpper(lo)
                       + Vector128.WidenLower(hi) + Vector128.WidenUpper(hi);
            }
            sum += Vector128.Sum(total);
        }
        for (; i < k; ++i) sum += activations[i] * weights[i];
        return sum;
    }
}
