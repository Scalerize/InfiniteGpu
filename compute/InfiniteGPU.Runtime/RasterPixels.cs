using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Convert packed, top-down rows after decoding. No native codec or file path is required.</summary>
public static class RasterPixels
{
    private static readonly Vector512<byte> Swap = SwapMask();

    public static byte[] Convert(ReadOnlySpan<byte> pixels, int width, int height,
        DecodedPixels source, DecodedPixels target)
    {
        if (width <= 0 || height <= 0 || !Enum.IsDefined(source) || !Enum.IsDefined(target) ||
            pixels.Length != checked(width * height * Channels(source)))
            throw new InvalidDataException("A packed image does not match the admitted dimensions.");
        if (source == target) return pixels.ToArray();
        byte[] output = GC.AllocateUninitializedArray<byte>(checked(width * height * Channels(target)));
        if (target == DecodedPixels.Grayscale) Gray(pixels, output, source == DecodedPixels.Bgr);
        else if (source == DecodedPixels.Grayscale) Expand(pixels, output);
        else SwapRedBlue(pixels, output);
        return output;
    }

    private static int Channels(DecodedPixels order) => order == DecodedPixels.Grayscale ? 1 : 3;

    private static Vector512<byte> SwapMask()
    {
        Span<byte> mask = stackalloc byte[64];
        for (byte i = 0; i < 63; i += 3)
        {
            mask[i] = (byte)(i + 2);
            mask[i + 1] = (byte)(i + 1);
            mask[i + 2] = i;
        }
        mask[63] = 63;
        return Vector512.Create((ReadOnlySpan<byte>)mask);
    }

    private static void SwapRedBlue(ReadOnlySpan<byte> pixels, Span<byte> output)
    {
        ref byte read = ref MemoryMarshal.GetReference(pixels);
        ref byte write = ref MemoryMarshal.GetReference(output);
        int i = 0;
        // The extra lane lies in the next pixel. Both spans own it, and the next step rewrites it.
        if (Vector512.IsHardwareAccelerated && Avx512Vbmi.IsSupported)
            for (; i <= pixels.Length - 64; i += 63)
                Vector512.Shuffle(Vector512.LoadUnsafe(ref read, (nuint)i), Swap).StoreUnsafe(ref write, (nuint)i);
        if (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported)
        {
            var mask = Swap.GetLower().GetLower();
            for (; i <= pixels.Length - 16; i += 15)
                Vector128.Shuffle(Vector128.LoadUnsafe(ref read, (nuint)i), mask).StoreUnsafe(ref write, (nuint)i);
        }
        for (; i < pixels.Length; i += 3)
        {
            output[i] = pixels[i + 2];
            output[i + 1] = pixels[i + 1];
            output[i + 2] = pixels[i];
        }
    }

    private static void Expand(ReadOnlySpan<byte> pixels, Span<byte> output)
    {
        int i = 0;
        if (Ssse3.IsSupported || AdvSimd.Arm64.IsSupported)
        {
            var mask = Vector128.Create((byte)0, 0, 0, 1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4, 4, 5);
            ref byte read = ref MemoryMarshal.GetReference(pixels);
            ref byte write = ref MemoryMarshal.GetReference(output);
            for (; i <= pixels.Length - 16; i += 5)
                Vector128.Shuffle(Vector128.LoadUnsafe(ref read, (nuint)i), mask).StoreUnsafe(ref write, (nuint)(3 * i));
        }
        for (; i < pixels.Length; i++)
            output[3 * i] = output[3 * i + 1] = output[3 * i + 2] = pixels[i];
    }

    private static void Gray(ReadOnlySpan<byte> pixels, Span<byte> output, bool blueFirst)
    {
        // BT.601 coefficients and integer rounding agree with the reference RGB to L conversion.
        uint first = blueFirst ? 7471u : 19595u, last = blueFirst ? 19595u : 7471u;
        int i = 0, j = 0;
        if (Sse41.IsSupported || AdvSimd.Arm64.IsSupported)
        {
            var mask = Vector128.Create((byte)0, 255, 255, 255, 3, 255, 255, 255,
                6, 255, 255, 255, 9, 255, 255, 255);
            // The high bit of an out-of-range index zeroes the unused bytes of each 32-bit lane.
            var increment = Vector128.Create(1u).AsByte();
            var green = mask + increment;
            var third = green + increment;
            var pack = Vector128.Create((byte)0, 4, 8, 12, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            ref byte read = ref MemoryMarshal.GetReference(pixels);
            for (; i <= pixels.Length - 16; i += 12, j += 4)
            {
                var block = Vector128.LoadUnsafe(ref read, (nuint)i);
                var a = Vector128.Shuffle(block, mask).AsUInt32();
                var b = Vector128.Shuffle(block, green).AsUInt32();
                var c = Vector128.Shuffle(block, third).AsUInt32();
                var sum = (a * first + b * 38470u + c * last + Vector128.Create(32768u)) >> 16;
                uint result = Vector128.Shuffle(sum.AsByte(), pack).AsUInt32().ToScalar();
                MemoryMarshal.Write(output[j..], in result);
            }
        }
        for (; i < pixels.Length; i += 3)
            output[j++] = (byte)((first * pixels[i] + 38470u * pixels[i + 1] + last * pixels[i + 2] + 32768u) >> 16);
    }
}
