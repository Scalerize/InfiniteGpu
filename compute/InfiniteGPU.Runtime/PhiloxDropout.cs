using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Runtime;

/// <summary>Device-independent, replayable retention masks. Dense, aligned FP32 tensors follow the
/// ATen Philox thread ordering for a grid with one pass. Each invocation consumes one four-word
/// block per logical thread. The private key never needs to leave the sender.</summary>
public static class PhiloxDropout
{
    public static ulong Fill(ulong seed, ulong offset, float keep, Span<byte> mask,
        CancellationToken token = default)
    {
        if ((offset & 3) != 0 || offset > ulong.MaxValue - 4 || !(keep > 0 && keep <= 1) ||
            !float.IsFinite(1f / keep) || mask.IsEmpty)
            throw new InvalidDataException("Invalid Philox dropout reservation.");
        token.ThrowIfCancellationRequested();
        int width = (mask.Length & 3) == 0 ? 4 : (mask.Length & 1) == 0 ? 2 : 1;
        ulong block = offset >> 2;
        int thread = 0, count = mask.Length / width;
        if (BitConverter.IsLittleEndian && (Avx512F.IsSupported || Avx2.IsSupported || AdvSimd.Arm64.IsSupported))
        {
            Span<float> random = stackalloc float[32];
            for (; thread <= count - 8; thread += 8)
            {
                if ((thread & 4095) == 0) token.ThrowIfCancellationRequested();
                CounterGenerator.Eight(seed, (ulong)thread, random, block);
                int start = thread * width;
                if (width == 4 && Avx512F.IsSupported)
                {
                    var p = Vector512.Create(keep);
                    for (int j = 0; j < 32; j += 16)
                    {
                        var lanes = Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(random), (nuint)j);
                        var ones = Vector512.LessThan(lanes, p).AsInt32() & Vector512.Create(1);
                        Avx512F.ConvertToVector128Byte(ones).StoreUnsafe(ref MemoryMarshal.GetReference(mask), (nuint)(start + j));
                    }
                }
                else
                {
                    for (int lane = 0; lane < 8; ++lane)
                        for (int j = 0; j < width; ++j)
                            mask[start + lane * width + j] = random[4 * lane + j] < keep ? (byte)1 : (byte)0;
                }
            }
        }
        Span<uint> words = stackalloc uint[4];
        for (; thread < count; ++thread)
        {
            if ((thread & 4095) == 0) token.ThrowIfCancellationRequested();
            CounterGenerator.Generate(seed, block, (ulong)thread, words);
            for (int j = 0; j < width; ++j)
                mask[thread * width + j] = CounterGenerator.Uniform(words[j]) < keep ? (byte)1 : (byte)0;
        }
        return offset + 4;
    }
}
