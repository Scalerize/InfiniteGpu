using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

internal static partial class GgmlVector
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void TritPlanes<T>(ReadOnlySpan<byte> row, ref T output, bool small) where T : IGroups, allows ref struct
    {
        int tail = small ? 2 : 4;
        int length = tail * 64;
        int bytes = tail * 13 + 2;
        Span<sbyte> codes = stackalloc sbyte[256];
        for (int first = 0; first < output.Length; first += length, row = row[bytes..])
        {
            float d = Scale(row[(bytes - 2)..]);
            var block = row[..bytes];
            ExpandTrits(block, codes, 8 * tail);
            ExpandTrits(block[(8 * tail)..], codes[(40 * tail)..], 4 * tail);
            for (int k = 0; k < tail; k++)
            {
                int value = block[12 * tail + k];
                for (int i = 0; i < 4; i++, value = value * 3 & 255)
                    codes[(60 + i) * tail + k] = (sbyte)((value * 3 >> 8) - 1);
            }
            for (int i = 0; i < length; i += 32)
                output.Add(MemoryMarshal.Read<Vector256<sbyte>>(MemoryMarshal.AsBytes(codes[i..])), d, d, 0, 0, first + i);
        }
    }

    private static void ExpandTrits(ReadOnlySpan<byte> data, Span<sbyte> codes, int width)
    {
        var input = width switch
        {
            32 => MemoryMarshal.Read<Vector256<byte>>(data),
            16 => MemoryMarshal.Read<Vector128<byte>>(data).ToVector256(),
            _ => Vector256.CreateScalar(MemoryMarshal.Read<ulong>(data)).AsByte()
        };
        // floor(3*x/256) changes at 86 and 171. Bias x by 128 to compare signed bytes.
        var lower = Vector256.Create((sbyte)-42);
        var upper = Vector256.Create((sbyte)42);
        for (int plane = 0; plane < 5; plane++)
        {
            var centered = (input ^ Vector256.Create((byte)128)).AsSByte();
            var digits = Avx2.CompareGreaterThan(lower, centered) - Avx2.CompareGreaterThan(centered, upper);
            // The shorter lanes overlap the next plane, whose write replaces the padding.
            MemoryMarshal.Write(MemoryMarshal.AsBytes(codes[(plane * width)..]), in digits);
            input = input + input + input;
        }
    }
}
