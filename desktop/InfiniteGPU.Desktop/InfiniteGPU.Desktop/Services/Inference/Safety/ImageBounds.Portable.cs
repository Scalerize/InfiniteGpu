using System;

namespace InfiniteGPU.Desktop.Services.Inference;

internal static partial class ImageBounds
{
    // Netpbm P1..P6. Parse ASCII numbers and comments without staging an unbounded line.
    private static (int Width, int Height) Portable(ReadOnlySpan<byte> data)
    {
        if (!Space(data[2])) throw Invalid();
        var header = data[..Math.Min(data.Length, MaxHeader)];
        int index = 2;
        int width = Number(header, ref index);
        int height = Number(header, ref index);
        bool bitmap = data[1] == '1' || data[1] == '4';
        if (!bitmap && Number(header, ref index) is < 1 or > 65535) throw Invalid();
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
