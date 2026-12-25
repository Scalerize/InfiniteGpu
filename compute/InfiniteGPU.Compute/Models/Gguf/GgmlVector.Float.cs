using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

internal static partial class GgmlVector
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Nibbles(Vector128<byte> packed) =>
        Vector256.Create(packed, Sse2.ShiftRightLogical(packed.AsUInt16(), 4).AsByte()) & Vector256.Create((byte)15);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<sbyte> Codebook(ReadOnlySpan<sbyte> values)
    {
        var units = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(values));
        return Vector256.Create(units, units);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void MxFloatFour<T>(ReadOnlySpan<byte> row, ref T output) where T : IGroups, allows ref struct
    {
        var table = Codebook(BlockMatrixReader.HalfUnits);
        for (int first = 0; first < output.Length; first += 32, row = row[17..])
        {
            var indices = Nibbles(MemoryMarshal.Read<Vector128<byte>>(row[1..]));
            float d = GgmlQuantization.MxScale(row[0]);
            output.Add(Avx2.Shuffle(table, indices.AsSByte()), d, d, 0, 0, first);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void NvFloatFour<T>(ReadOnlySpan<byte> row, ref T output) where T : IGroups, allows ref struct
    {
        var table = Codebook(BlockMatrixReader.HalfUnits);
        for (int first = 0; first < output.Length; first += 64, row = row[36..])
        {
            for (int g = 0; g < 4; g += 2)
            {
                var pair = Nibbles(MemoryMarshal.Read<Vector128<byte>>(row[(4 + g * 8)..]));
                // NV groups store eight low codes followed by eight high codes for each scale.
                var indices = Avx2.Permute4x64(pair.AsUInt64(), 0xd8).AsSByte();
                output.Add(Avx2.Shuffle(table, indices), GgmlQuantization.NvScale(row[g]),
                    GgmlQuantization.NvScale(row[g + 1]), 0, 0, first + g * 16);
            }
        }
    }
}
