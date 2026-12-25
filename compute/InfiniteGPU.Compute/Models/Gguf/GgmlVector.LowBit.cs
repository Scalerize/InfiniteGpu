using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

internal static partial class GgmlVector
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Nonlinear<T>(ReadOnlySpan<byte> row, ref T output, bool grouped) where T : IGroups, allows ref struct
    {
        var table = Codebook(GgmlQuantization.NonlinearValues);
        int groups = grouped ? 8 : 1, start = grouped ? 8 : 2;
        for (int first = 0; first < output.Length; row = row[(start + groups * 16)..])
        {
            float step = Scale(row);
            for (int group = 0; group < groups; ++group, first += 32)
            {
                float d = grouped ? step * GgmlQuantization.NonlinearScale(row, group) : step;
                var codes = Nibbles(MemoryMarshal.Read<Vector128<byte>>(row[(start + group * 16)..]));
                output.Add(Avx2.Shuffle(table, codes.AsSByte()), d, d, 0, 0, first);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<sbyte> BitSigns(uint negative)
    {
        var select = Vector256.Create(0UL, 0x0101010101010101UL, 0x0202020202020202UL, 0x0303030303030303UL).AsByte();
        var bits = Vector256.Create(0x8040201008040201UL).AsByte();
        var lanes = Avx2.Shuffle(Vector256.Create(negative).AsByte(), select);
        var set = Avx2.CompareEqual(lanes & bits, bits);
        return (set | Vector256.Create((byte)1)).AsSByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Importance<T>(GgmlType type, ReadOnlySpan<byte> row, ref T output) where T : IGroups, allows ref struct
    {
        int bytes = GgmlBlock.For(type).Bytes;
        bool signed = type is GgmlType.IQ1_S or GgmlType.IQ1_M;
        for (int first = 0; first < output.Length; first += 256, row = row[bytes..])
        {
            var block = new ImportanceBlock(type, row[..bytes]);
            for (int group = 0; group < 8; ++group)
            {
                var values = block.Read(group);
                var codes = Vector256.Create(values.A, values.B, values.C, values.D).AsSByte();
                if (!signed) codes = Avx2.Sign(codes, BitSigns(values.Signs));
                output.Add(codes, values.Low, values.High, 0, 0, first + group * 32);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Binary<T>(ReadOnlySpan<byte> row, ref T output) where T : IGroups, allows ref struct
    {
        for (int first = 0; first < output.Length; first += 128, row = row[18..])
        {
            float d = Scale(row);
            for (int offset = 0; offset < 16; offset += 4)
            {
                uint chunk = MemoryMarshal.Read<uint>(row[(offset + 2)..]);
                output.Add(BitSigns(~chunk), d, d, 0, 0, first + offset * 8);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Pairs<T>(ReadOnlySpan<byte> row, ref T output) where T : IGroups, allows ref struct
    {
        var mask = Vector128.Create((byte)3);
        for (int first = 0; first < output.Length; first += 64, row = row[18..])
        {
            float d = Scale(row);
            var bits = MemoryMarshal.Read<Vector128<ushort>>(row[2..]);
            var a = bits.AsByte() & mask;
            var b = Sse2.ShiftRightLogical(bits, 2).AsByte() & mask;
            var c = Sse2.ShiftRightLogical(bits, 4).AsByte() & mask;
            var e = Sse2.ShiftRightLogical(bits, 6).AsByte() & mask;
            var even = Vector256.Create(Sse2.UnpackLow(a, c), Sse2.UnpackHigh(a, c));
            var odd = Vector256.Create(Sse2.UnpackLow(b, e), Sse2.UnpackHigh(b, e));
            var low = Avx2.UnpackLow(even, odd);
            var high = Avx2.UnpackHigh(even, odd);
            output.Add(Avx2.Permute2x128(low, high, 0x20).AsSByte(), d, d, d, d, first);
            output.Add(Avx2.Permute2x128(low, high, 0x31).AsSByte(), d, d, d, d, first + 32);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TwoBitPlanes<T>(ReadOnlySpan<byte> row, ref T output) where T : IGroups, allows ref struct
    {
        var mask = Vector256.Create((byte)3);
        for (int first = 0; first < output.Length; first += 256, row = row[66..])
        {
            float d = Scale(row[64..]);
            for (int group = 0; group < 64; group += 32)
            {
                var bits = MemoryMarshal.Read<Vector256<ushort>>(row[group..]);
                for (int plane = 0; plane < 4; ++plane)
                {
                    output.Add((bits.AsByte() & mask).AsSByte(), d, d, d, d, first + 4 * group + 32 * plane);
                    bits = Avx2.ShiftRightLogical(bits, 2);
                }
            }
        }
    }
}
