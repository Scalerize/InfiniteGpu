using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

internal static partial class GgmlVector
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void SmallK<T>(ReadOnlySpan<byte> row, ref T output, bool signed) where T : IGroups, allows ref struct
    {
        int bytes = signed ? 110 : 84;
        var low = Vector256.Create((byte)3);
        for (int first = 0; first < output.Length; first += 256, row = row[bytes..])
        {
            float d = Scale(row[(signed ? 108 : 80)..]);
            float m = signed ? 0 : Scale(row[82..]);
            var signs = signed ? MemoryMarshal.Read<Vector256<ushort>>(row) : default;
            ulong lower = signed ? BinaryPrimitives.ReadUInt64LittleEndian(row[96..]) : 0;
            uint upper = signed ? BinaryPrimitives.ReadUInt32LittleEndian(row[104..]) : 0;
            for (int half = 0; half < 2; ++half)
            {
                var plane = MemoryMarshal.Read<Vector256<ushort>>(row[((signed ? 32 : 16) + half * 32)..]);
                // Q3 stores eight low nibbles per half and four two-bit planes in its final
                // word. Reconstruct the eight six-bit factors together, one per byte.
                ulong scales = signed
                    ? (lower & 0x0f0f0f0f0f0f0f0fUL) | ((upper << 4) & 0x30303030u) |
                        (ulong)((upper << 2) & 0x30303030u) << 32
                    : BinaryPrimitives.ReadUInt64LittleEndian(row[(half * 8)..]);
                lower >>= 4;
                upper >>= 4;
                for (int pair = 0; pair < 4; ++pair)
                {
                    var q = plane.AsByte() & low;
                    int group = half * 8 + pair * 2;
                    int lo = (byte)scales, hi = (byte)(scales >> 8);
                    scales >>= 16;
                    float a, b, am, bm;
                    if (signed)
                    {
                        var bit = signs.AsByte() & Vector256.Create((byte)1);
                        q -= Avx2.CompareEqual(bit, Vector256<byte>.Zero) & Vector256.Create((byte)4);
                        signs = Avx2.ShiftRightLogical(signs, 1);
                        a = d * (lo - 32);
                        b = d * (hi - 32);
                        am = bm = 0;
                    }
                    else
                    {
                        a = d * (lo & 15);
                        b = d * (hi & 15);
                        am = m * (lo >> 4);
                        bm = m * (hi >> 4);
                    }
                    output.Add(q.AsSByte(), a, b, am, bm, first + group * 16);
                    plane = Avx2.ShiftRightLogical(plane, 2);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void EightK<T>(ReadOnlySpan<byte> row, ref T output) where T : IGroups, allows ref struct
    {
        for (int first = 0; first < output.Length; first += 256, row = row[292..])
        {
            float d = GgmlQuantization.Single(row);
            for (int i = 0; i < 256; i += 32)
                output.Add(MemoryMarshal.Read<Vector256<sbyte>>(row[(4 + i)..]), d, d, 0, 0, first + i);
        }
    }
}
