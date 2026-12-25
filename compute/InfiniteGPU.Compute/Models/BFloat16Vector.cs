using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace InfiniteGPU.Compute.Models;

internal static class BFloat16Vector
{
    // All scales are validated before decoding. A finite product can overflow to
    // infinity but never yields NaN. Round the register to nearest-even before packing.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector512<uint> Round(Vector512<float> value)
    {
        var bits = value.AsUInt32();
        return (bits + Vector512.Create(0x7fffu) + ((bits >> 16) & Vector512<uint>.One)) >> 16;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<uint> Round(Vector256<float> value)
    {
        var bits = value.AsUInt32();
        return (bits + Vector256.Create(0x7fffu) + ((bits >> 16) & Vector256<uint>.One)) >> 16;
    }
}
