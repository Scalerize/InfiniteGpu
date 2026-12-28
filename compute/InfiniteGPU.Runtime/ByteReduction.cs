using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Runtime;

internal static class ByteReduction
{
    // SAD against zero sums eight bytes at a time. Toggling the sign bit
    // maps sbyte to [0,255] without widening or copying the input row.
    internal static int Sum(ReadOnlySpan<byte> values, bool signed, CancellationToken token)
    {
        ref byte start = ref MemoryMarshal.GetReference(values);
        byte bias = signed ? (byte)128 : (byte)0;
        int i = 0, sum = 0;
        if (Avx512BW.IsSupported && values.Length >= 64)
        {
            var shift = Vector512.Create(bias);
            var total = Vector512<ulong>.Zero;
            for (; i <= values.Length - 64; i += 64)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                var v = Vector512.LoadUnsafe(ref start, (nuint)i) ^ shift;
                total += Avx512BW.SumAbsoluteDifferences(v, Vector512<byte>.Zero).AsUInt64();
            }
            sum = (int)Vector512.Sum(total);
        }
        if (Avx2.IsSupported && values.Length - i >= 32)
        {
            var shift = Vector256.Create(bias);
            var total = Vector256<ulong>.Zero;
            for (; i <= values.Length - 32; i += 32)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                var v = Vector256.LoadUnsafe(ref start, (nuint)i) ^ shift;
                total += Avx2.SumAbsoluteDifferences(v, Vector256<byte>.Zero).AsUInt64();
            }
            sum += (int)Vector256.Sum(total);
        }
        if (Sse2.IsSupported && values.Length - i >= 16)
        {
            var shift = Vector128.Create(bias);
            var total = Vector128<ulong>.Zero;
            for (; i <= values.Length - 16; i += 16)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                var v = Vector128.LoadUnsafe(ref start, (nuint)i) ^ shift;
                total += Sse2.SumAbsoluteDifferences(v, Vector128<byte>.Zero).AsUInt64();
            }
            sum += (int)Vector128.Sum(total);
        }
        sum -= i * bias;
        if (AdvSimd.Arm64.IsSupported)
        {
            for (; i <= values.Length - 16; i += 16)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                var v = Vector128.LoadUnsafe(ref start, (nuint)i);
                sum += signed ? AdvSimd.Arm64.AddAcrossWidening(v.AsSByte()).ToScalar()
                              : AdvSimd.Arm64.AddAcrossWidening(v).ToScalar();
            }
        }
        for (; i < values.Length; ++i)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            sum += signed ? unchecked((sbyte)values[i]) : (int)values[i];
        }
        return sum;
    }
}
