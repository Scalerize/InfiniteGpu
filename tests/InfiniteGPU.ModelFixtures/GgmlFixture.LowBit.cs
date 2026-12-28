using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.HubTests;

internal static partial class GgmlFixture
{
    private static void PackBinaryCodes(GgmlType type, Span<byte> data, Span<float> expected, Random random, float d)
    {
        bool planes = type == GgmlType.TQ2_0;
        bool binary = type == GgmlType.Q1_0;
        int bits = binary ? 1 : 2;
        data.Clear();
        WriteHalf(planes ? data[^2..] : data, d);
        for (int i = 0; i < expected.Length; ++i)
        {
            int value = random.Next(1 << bits);
            int index = planes ? i / 128 * 32 + i % 32 : 2 + i * bits / 8;
            int shift = planes ? i % 128 / 32 * 2 : i * bits % 8;
            data[index] |= (byte)(value << shift);
            expected[i] = ((binary ? value * 2 : value) - 1) * d;
        }
    }

    private static void PackTrits(Span<byte> data, Span<float> expected, Random random, float d)
    {
        WriteHalf(data[^2..], d);
        int start = 0, offset = 0;
        ReadOnlySpan<int> widths = data.Length == 54 ? [32, 16, 4] : [16, 8, 2];
        foreach (int width in widths)
        {
            int digits = width < 8 ? 4 : 5;
            for (int j = 0; j < width; j++)
            {
                int value = 0, denominator = 1;
                for (int n = 0; n < digits; ++n)
                {
                    int q = random.Next(-1, 2);
                    expected[start + n * width + j] = q * d;
                    value = 3 * value + (q + 1);
                    denominator *= 3;
                }
                data[offset++] = (byte)Math.Ceiling(256d * value / denominator);
            }
            start += width * digits;
        }
    }

    private static void PackNonlinear(Span<byte> data, Span<float> expected, Random random, float d)
    {
        ReadOnlySpan<int> values = [-127, -104, -83, -65, -49, -35, -22, -10, 1, 13, 25, 38, 53, 69, 89, 113];
        data.Clear();
        WriteHalf(data, d);
        bool xs = data.Length == 136;
        int offset = xs ? 8 : 2;
        for (int group = 0; group < expected.Length / 32; ++group)
        {
            int scale = xs ? random.Next(64) : 33;
            if (xs)
            {
                data[2 + group / 4] |= (byte)(scale / 16 << (group % 4 * 2));
                data[4 + group / 2] |= (byte)(scale % 16 << (group % 2 * 4));
            }
            for (int i = 0; i < 32; i++)
            {
                int q = random.Next(16);
                data[offset + i % 16] |= (byte)(q << (i / 16 * 4));
                expected[32 * group + i] = d * (scale - 32) * values[q];
            }
            offset += 16;
        }
    }
}
