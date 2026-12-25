using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace InfiniteGPU.Compute.Models;

/// <summary>Expand 16-bit weights in their FP32 destination, without a second tile.</summary>
internal static class HalfPrecisionRows
{
    internal static void Expand(Span<float> target, bool bfloat)
    {
        var packed = MemoryMarshal.Cast<float, ushort>(target)[..target.Length];
        int blocks = Vector.IsHardwareAccelerated ? packed.Length / Vector<ushort>.Count : 0;
        // The last partial block must be widened first, before an overlapping
        // destination store can touch any of its packed words.
        for (int i = target.Length - 1; i >= blocks * Vector<ushort>.Count; --i)
            target[i] = bfloat ? BitConverter.Int32BitsToSingle(packed[i] << 16)
                : (float)BitConverter.UInt16BitsToHalf(packed[i]);

        var input = MemoryMarshal.Cast<ushort, Vector<ushort>>(packed);
        var output = MemoryMarshal.Cast<float, Vector<uint>>(target);
        for (int i = blocks - 1; i >= 0; --i)
        {
            Vector.Widen(input[i], out var low, out var high);
            output[2 * i] = bfloat ? low << 16 : ExpandHalf(low);
            output[2 * i + 1] = bfloat ? high << 16 : ExpandHalf(high);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> ExpandHalf(Vector<uint> words)
    {
        var magnitude = words & new Vector<uint>(0x7fff);
        var sign = (words & new Vector<uint>(0x8000)) << 16;
        // The exponent bias changes from 15 to 127. FP16 subnormals have a
        // spacing of 2^-24, exactly the spacing of FP32 values in [0.5, 1).
        var normal = (magnitude << 13) + new Vector<uint>(0x38000000);
        var subnormal = Vector.AsVectorSingle(magnitude + new Vector<uint>(0x3f000000)) - new Vector<float>(0.5f);
        var result = Vector.ConditionalSelect(Vector.LessThan(magnitude, new Vector<uint>(0x400)),
            Vector.AsVectorUInt32(subnormal), normal);
        var infinity = new Vector<uint>(0x7c00);
        if (Vector.GreaterThanOrEqualAny(magnitude, infinity))
        {
            // Preserve sign and payload. The scalar Half-to-float cast quiets signaling NaNs.
            result += Vector.GreaterThanOrEqual(magnitude, infinity) & new Vector<uint>(0x38000000);
            result |= Vector.GreaterThan(magnitude, infinity) & new Vector<uint>(0x00400000);
        }
        return result | sign;
    }
}
