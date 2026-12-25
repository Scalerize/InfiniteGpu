using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

internal static partial class GgmlVector
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MediumK<T>(ReadOnlySpan<byte> row, ref T output, bool fifthBit) where T : IGroups, allows ref struct
    {
        var mask = Vector256.Create((byte)15);
        int bytes = fifthBit ? 176 : 144;
        for (int first = 0; first < output.Length; first += 256, row = row[bytes..])
        {
            float d = Scale(row), m = Scale(row[2..]);
            // Reconstruct eight scale/minimum pairs in byte lanes. The last four borrow
            // the top two bits of the first four, then draw four bits from the final word.
            uint s = BinaryPrimitives.ReadUInt32LittleEndian(row[4..]);
            uint b = BinaryPrimitives.ReadUInt32LittleEndian(row[8..]);
            uint t = BinaryPrimitives.ReadUInt32LittleEndian(row[12..]);
            ulong scales = (s & 0x3f3f3f3fu) | (ulong)(((s >> 2) & 0x30303030u) | (t & 0x0f0f0f0fu)) << 32;
            ulong minima = (b & 0x3f3f3f3fu) | (ulong)(((b >> 2) & 0x30303030u) | ((t >> 4) & 0x0f0f0f0fu)) << 32;
            var top = fifthBit ? MemoryMarshal.Read<Vector256<ushort>>(row[16..]) : default;
            for (int pair = 0; pair < 4; pair++)
            {
                var packed = MemoryMarshal.Read<Vector256<byte>>(row[(bytes - 128 + pair * 32)..]);
                var lower = packed & mask;
                var upper = Avx2.ShiftRightLogical(packed.AsUInt16(), 4).AsByte() & mask;
                if (fifthBit)
                {
                    var bit = Vector256.Create((byte)16);
                    lower |= Avx2.ShiftLeftLogical(top, 4).AsByte() & bit;
                    upper |= Avx2.ShiftLeftLogical(top, 3).AsByte() & bit;
                    top = Avx2.ShiftRightLogical(top, 2);
                }
                float lo = d * (byte)scales, hi = d * (byte)(scales >> 8);
                float a = m * (byte)minima, bMin = m * (byte)(minima >> 8);
                output.Add(lower.AsSByte(), lo, lo, a, a, first + pair * 64);
                output.Add(upper.AsSByte(), hi, hi, bMin, bMin, first + pair * 64 + 32);
                scales >>= 16;
                minima >>= 16;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Six<T>(ReadOnlySpan<byte> row, ref T output) where T : IGroups, allows ref struct
    {
        var lower = Vector256.Create((byte)15);
        var upper = Vector256.Create((byte)48);
        var bias = Vector256.Create((byte)32);
        for (int first = 0; first < output.Length; first += 256, row = row[210..])
        {
            float d = Scale(row[208..]);
            for (int half = 0; half < 2; half++)
            {
                var a = MemoryMarshal.Read<Vector256<byte>>(row[(half * 64)..]);
                var b = MemoryMarshal.Read<Vector256<byte>>(row[(half * 64 + 32)..]);
                var top = MemoryMarshal.Read<Vector256<ushort>>(row[(128 + half * 32)..]);
                var factors = MemoryMarshal.Cast<byte, sbyte>(row.Slice(192 + half * 8, 8));
                int start = first + half * 128;
                var q0 = (a & lower) | (Avx2.ShiftLeftLogical(top, 4).AsByte() & upper);
                var q1 = (b & lower) | (Avx2.ShiftLeftLogical(top, 2).AsByte() & upper);
                var q2 = (Avx2.ShiftRightLogical(a.AsUInt16(), 4).AsByte() & lower) | (top.AsByte() & upper);
                var q3 = (Avx2.ShiftRightLogical(b.AsUInt16(), 4).AsByte() & lower) |
                    (Avx2.ShiftRightLogical(top, 2).AsByte() & upper);
                output.Add((q0 - bias).AsSByte(), d * factors[0], d * factors[1], 0, 0, start);
                output.Add((q1 - bias).AsSByte(), d * factors[2], d * factors[3], 0, 0, start + 32);
                output.Add((q2 - bias).AsSByte(), d * factors[4], d * factors[5], 0, 0, start + 64);
                output.Add((q3 - bias).AsSByte(), d * factors[6], d * factors[7], 0, 0, start + 96);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Legacy<T>(ReadOnlySpan<byte> row, ref T output, GgmlType type, int bytes) where T : IGroups, allows ref struct
    {
        bool affine = type is GgmlType.Q4_1 or GgmlType.Q5_1;
        bool fifthBit = type is GgmlType.Q5_0 or GgmlType.Q5_1;
        for (int first = 0; first < output.Length; first += 32, row = row[bytes..])
        {
            float scale = Scale(row), minimum = affine ? -Scale(row[2..]) : 0;
            Vector256<sbyte> codes;
            if (type is GgmlType.Q8_0 or GgmlType.Q8_1)
                codes = MemoryMarshal.Read<Vector256<sbyte>>(row[(bytes - 32)..]);
            else
            {
                var block = MemoryMarshal.Read<Vector128<byte>>(row[(bytes - 16)..]);
                var pair = Vector256.Create(block, Sse2.ShiftRightLogical(block.AsUInt16(), 4).AsByte());
                var center = affine ? Vector256<byte>.Zero : Vector256.Create((byte)8);
                if (fifthBit)
                {
                    // Expand the 32 sign bits without a table or scalar per-lane shifts.
                    var signs = Vector256.Create(BinaryPrimitives.ReadUInt32LittleEndian(row[(bytes - 20)..])).AsByte();
                    var spread = Avx2.Shuffle(signs, Vector256.Create(0UL, 0x0101010101010101UL,
                        0x0202020202020202UL, 0x0303030303030303UL).AsByte());
                    var bits = spread & Vector256.Create(0x8040201008040201UL).AsByte();
                    var high = Vector256.Create((byte)16);
                    center = Avx2.CompareEqual(bits, Vector256<byte>.Zero) & high;
                    if (affine) center -= high;
                }
                codes = ((pair & Vector256.Create((byte)15)) - center).AsSByte();
            }
            output.Add(codes, scale, scale, minimum, minimum, first);
        }
    }
}
