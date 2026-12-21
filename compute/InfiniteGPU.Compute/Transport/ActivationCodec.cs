using System.Numerics;
using System.Runtime.InteropServices;

namespace InfiniteGPU.Compute.Transport;

/// <summary>Transfer native BF16 activations without rounding any bit of the source float.</summary>
internal static class ActivationCodec
{
    internal static bool CanPack(ReadOnlySpan<float> values)
    {
        if (values.IsEmpty) return false;
        var bits = MemoryMarshal.Cast<float, uint>(values);
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var low = new Vector<uint>(ushort.MaxValue);
            for (; i <= bits.Length - Vector<uint>.Count; i += Vector<uint>.Count)
                if ((new Vector<uint>(bits[i..]) & low) != Vector<uint>.Zero) return false;
        }
        for (; i < bits.Length; i++)
            if ((bits[i] & ushort.MaxValue) != 0) return false;
        return true;
    }

    internal static void Write(ReadOnlySpan<float> values, Span<byte> destination, bool packed)
    {
        if (!packed)
        {
            MemoryMarshal.AsBytes(values).CopyTo(destination);
            return;
        }

        var source = MemoryMarshal.Cast<float, uint>(values);
        var target = MemoryMarshal.Cast<byte, ushort>(destination);
        int i = 0;
        if (Vector.IsHardwareAccelerated)
            for (; i <= source.Length - Vector<ushort>.Count; i += Vector<ushort>.Count)
            {
                var a = new Vector<uint>(source[i..]) >>> 16;
                var b = new Vector<uint>(source[(i + Vector<uint>.Count)..]) >>> 16;
                Vector.Narrow(a, b).CopyTo(target[i..]);
            }
        for (; i < source.Length; i++) target[i] = (ushort)(source[i] >> 16);
    }

    internal static float[]? Read(ReadOnlySpan<byte> payload, bool packed)
    {
        if (payload.IsEmpty) return null;
        if (!packed) return MemoryMarshal.Cast<byte, float>(payload).ToArray();

        var source = MemoryMarshal.Cast<byte, ushort>(payload);
        var result = GC.AllocateUninitializedArray<float>(source.Length);
        var target = MemoryMarshal.Cast<float, uint>(result.AsSpan());
        int i = 0;
        if (Vector.IsHardwareAccelerated)
            for (; i <= source.Length - Vector<ushort>.Count; i += Vector<ushort>.Count)
            {
                Vector.Widen(new Vector<ushort>(source[i..]), out var a, out var b);
                (a << 16).CopyTo(target[i..]);
                (b << 16).CopyTo(target[(i + Vector<uint>.Count)..]);
            }
        for (; i < source.Length; i++) target[i] = (uint)source[i] << 16;
        return result;
    }
}
