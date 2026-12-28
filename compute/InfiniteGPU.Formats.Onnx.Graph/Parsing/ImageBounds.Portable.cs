using System;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal static partial class ImageBounds
{
    // Only binary P5/P6 with full 8-bit samples can be consumed without the isolated codec.
    internal static bool TryReadPixels(ReadOnlySpan<byte> data, RasterExtent expected, DecodedPixels target,
        out byte[] pixels)
    {
        pixels = [];
        if (data.Length < 3 || data[0] != 'P' || data[1] is not ((byte)'5' or (byte)'6')) return false;
        var (width, height) = Portable(data, out int start, out int maximum);
        if (width <= 0 || height <= 0 || expected != new RasterExtent(width, height) ||
            width > MaxSide || height > MaxSide || expected.Pixels > MaxPixels) throw Invalid();
        if (maximum != 255) return false;
        int depth = data[1] == '6' ? 3 : 1;
        if (data.Length - start != expected.Pixels * depth) return false;
        pixels = RasterPixels.Convert(data[start..], width, height,
            depth == 3 ? DecodedPixels.Rgb : DecodedPixels.Grayscale, target);
        return true;
    }

    // Netpbm P1..P6. Parse ASCII numbers and comments without staging an unbounded line.
    private static (int Width, int Height) Portable(ReadOnlySpan<byte> data, out int start, out int maximum)
    {
        if (!Space(data[2])) throw Invalid();
        var header = data[..Math.Min(data.Length, MaxHeader)];
        int index = 2;
        int width = Number(header, ref index);
        int height = Number(header, ref index);
        bool bitmap = data[1] == '1' || data[1] == '4';
        maximum = bitmap ? 1 : Number(header, ref index);
        if (maximum is < 1 or > 65535) throw Invalid();
        start = index + 1;
        return (width, height);

        static bool Space(byte b) => b is 9 or 10 or 11 or 12 or 13 or 32;

        static int Number(ReadOnlySpan<byte> source, ref int index)
        {
            while (index < source.Length)
            {
                if (source[index] == '#')
                {
                    while (index < source.Length && source[index] is not (10 or 13)) ++index;
                }
                else if (Space(source[index])) ++index;
                else break;
            }
            int start = index;
            int value = 0;
            while (index < source.Length && source[index] is >= (byte)'0' and <= (byte)'9')
            {
                int digit = source[index++] - '0';
                if (value > (int.MaxValue - digit) / 10) throw Invalid();
                value = value * 10 + digit;
            }
            if (index == start || index == source.Length || !Space(source[index])) throw Invalid();
            return value;
        }
    }
}
