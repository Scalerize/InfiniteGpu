using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using CommunityToolkit.HighPerformance;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Philox4x32-10 for tensor sampling. The key and the 128-bit block index are integer values.</summary>
internal static class CounterGenerator
{
    private const uint Left = 0xd2511f53, Right = 0xcd9e8d57;
    private const uint DeltaLow = 0x9e3779b9, DeltaHigh = 0xbb67ae85;
    private const float Inverse = 1f / 4294967296f;

    internal static TensorSpec Shape(CounterRandom sample, TensorSpec[] inputs)
    {
        if (inputs is not [{ Type: ScalarType.Float32, VariableAxis: null } shape] ||
            unchecked((ulong)sample.Offset) > ulong.MaxValue - (ulong)(shape.Bytes / sizeof(float)))
            throw new InvalidDataException("Invalid counter sequence extent.");
        return shape;
    }

    internal static void Run(CounterRandom sample, TensorSpec[] inputs, Span<byte> result, CancellationToken token)
    {
        if (Shape(sample, inputs).Bytes != result.Length) throw new InvalidDataException("Invalid sequence buffer.");
        Fill(unchecked((ulong)sample.Seed), unchecked((ulong)sample.Offset), result.Cast<byte, float>(), token);
    }

    internal static void Fill(ulong seed, ulong offset, Span<float> destination, CancellationToken token)
    {
        ulong block = offset >> 2;
        int skip = (int)(offset & 3);
        Span<uint> four = stackalloc uint[4];
        int i = 0;
        token.ThrowIfCancellationRequested();
        if (skip != 0)
        {
            Generate(seed, block++, 0, four);
            for (int j = skip; i < destination.Length && j < 4; j++) destination[i++] = Uniform(four[j]);
        }
        if (BitConverter.IsLittleEndian && (Avx512F.IsSupported || Avx2.IsSupported || AdvSimd.Arm64.IsSupported))
        {
            int check = i;
            for (; i <= destination.Length - 32; i += 32, block += 8)
            {
                if (i == check)
                {
                    token.ThrowIfCancellationRequested();
                    check += 16384;
                }
                Eight(seed, block, destination[i..]);
            }
        }
        int tick = 0;
        while (i < destination.Length)
        {
            if ((tick++ & 4095) == 0) token.ThrowIfCancellationRequested();
            Generate(seed, block++, 0, four);
            for (int j = 0; i < destination.Length && j < 4; j++) destination[i++] = Uniform(four[j]);
        }
    }

    internal static void Generate(ulong seed, ulong block, ulong stream, Span<uint> output)
    {
        unchecked
        {
            uint a = (uint)block, b = (uint)(block >> 32), c = (uint)stream, d = (uint)(stream >> 32);
            uint low = (uint)seed, high = (uint)(seed >> 32);
            for (int i = 0; i < 10; i++)
            {
                ulong x = (ulong)a * Left, y = (ulong)c * Right;
                a = (uint)(y >> 32) ^ b ^ low;
                b = (uint)y;
                c = (uint)(x >> 32) ^ d ^ high;
                d = (uint)x;
                low += DeltaLow;
                high += DeltaHigh;
            }
            output[0] = a;
            output[1] = b;
            output[2] = c;
            output[3] = d;
        }
    }

    internal static void Eight(ulong seed, ulong start, Span<float> result, ulong? fixedBlock = null)
    {
        var mask = Vector512.Create((ulong)uint.MaxValue);
        var indices = Vector512.Create(start) + Vector512<ulong>.Indices;
        var counters = fixedBlock is ulong block ? Vector512.Create(block) : indices;
        var streams = fixedBlock.HasValue ? indices : Vector512<ulong>.Zero;
        var a = counters & mask;
        var b = counters >> 32;
        var c = streams & mask;
        var d = streams >> 32;
        uint low = unchecked((uint)seed), high = (uint)(seed >> 32);
        for (int round = 0; round < 10; round++)
        {
            var x = WideMultiply(a, Left);
            var y = WideMultiply(c, Right);
            a = (y >> 32) ^ b ^ Vector512.Create((ulong)low);
            b = y & mask;
            c = (x >> 32) ^ d ^ Vector512.Create((ulong)high);
            d = x & mask;
            low = unchecked(low + DeltaLow);
            high = unchecked(high + DeltaHigh);
        }

        // Pack pairs of columns, then interleave four consecutive words per counter.
        var ab = a | (b << 32);
        var cd = c | (d << 32);
        Span<ulong> halves = stackalloc ulong[16];
        ab.CopyTo(halves);
        cd.CopyTo(halves[8..]);
        var destination = result[..32].Cast<float, ulong>();
        for (int j = 0; j < 8; j++)
        {
            destination[2 * j] = halves[j];
            destination[2 * j + 1] = halves[8 + j];
        }
        ref float address = ref MemoryMarshal.GetReference(result);
        var scale = Vector512.Create(Inverse);
        var half = Vector512.Create(Inverse / 2);
        var first = Vector512.LoadUnsafe(ref address).AsUInt32();
        var second = Vector512.LoadUnsafe(ref address, 16).AsUInt32();
        (Vector512.ConvertToSingle(first) * scale + half).StoreUnsafe(ref address);
        (Vector512.ConvertToSingle(second) * scale + half).StoreUnsafe(ref address, 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> WideMultiply(Vector512<ulong> value, uint factor)
    {
        if (Avx512F.IsSupported)
            return Avx512F.Multiply(value.AsUInt32(), Vector512.Create(factor));
        if (Avx2.IsSupported)
        {
            var repeated = Vector256.Create(factor);
            return Vector512.Create(Avx2.Multiply(value.GetLower().AsUInt32(), repeated),
                Avx2.Multiply(value.GetUpper().AsUInt32(), repeated));
        }
        var words = Vector512.Narrow(value, Vector512<ulong>.Zero).GetLower();
        var pair = Vector64.Create(factor);
        return Vector512.Create(Vector256.Create(
                AdvSimd.MultiplyWideningLower(words.GetLower().GetLower(), pair),
                AdvSimd.MultiplyWideningLower(words.GetLower().GetUpper(), pair)),
            Vector256.Create(
                AdvSimd.MultiplyWideningLower(words.GetUpper().GetLower(), pair),
                AdvSimd.MultiplyWideningLower(words.GetUpper().GetUpper(), pair)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Uniform(uint word) => word * Inverse + Inverse / 2;
}
