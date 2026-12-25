namespace InfiniteGPU.Compute.Models;

internal static partial class GgmlQuantization
{
    // Sixteen groups of 16 lanes. Low bits are arranged as two groups per 32-byte plane.
    private static void SmallK(ReadOnlySpan<byte> input, Span<float> output, bool signed)
    {
        var quants = signed ? input[32..96] : input[16..80];
        var scales = signed ? input[96..108] : input[..16];
        float step = Half(input[(signed ? 108 : 80)..]);
        float minimum = signed ? 0f : Half(input[82..]);
        for (int group = 0; group < 16; ++group)
        {
            int scale = signed ? ((scales[group % 8] >> (group / 8 * 4)) & 15) |
                ((scales[8 + group % 4] >> (group / 4 * 2)) & 3) << 4 : scales[group] & 15;
            float d = step * (signed ? scale - 32 : scale);
            float offset = signed ? 0 : minimum * (scales[group] >> 4);
            int plane = (group / 2 % 4) * 2;
            for (int i = 0; i < 16; ++i)
            {
                int lane = (group % 2) * 16 + i;
                int q = (quants[group / 8 * 32 + lane] >> plane) & 3;
                if (signed && (input[lane] & (1 << (group / 2))) == 0) q -= 4;
                output[group * 16 + i] = d * q - offset;
            }
        }
    }

    // Eight groups of 32 lanes share a scale and a minimum. The second four groups borrow
    // the two high bits of the first four groups' scale/minimum bytes.
    private static void MediumK(ReadOnlySpan<byte> input, Span<float> output, bool fifthBit)
    {
        float step = Half(input), minimum = Half(input[2..]);
        var scales = input[4..16];
        var quants = input[^128..];
        for (int group = 0; group < 8; ++group)
        {
            int scale = group < 4 ? scales[group] & 63 : (scales[group + 4] & 15) | (scales[group - 4] >> 6) << 4;
            int bias = group < 4 ? scales[group + 4] & 63 : (scales[group + 4] >> 4) | (scales[group] >> 6) << 4;
            float d = step * scale, m = minimum * bias;
            int shift = (group & 1) * 4;
            int start = group / 2 * 32;
            for (int i = 0; i < 32; ++i)
            {
                int q = quants[start + i] >> shift & 15;
                if (fifthBit) q |= (input[16 + i] >> group & 1) << 4;
                output[group * 32 + i] = d * q - m;
            }
        }
    }

    private static void SixK(ReadOnlySpan<byte> input, Span<float> output)
    {
        float step = Half(input[208..]);
        for (int group = 0; group < 16; ++group)
        {
            float scale = step * unchecked((sbyte)input[192 + group]);
            int lowStart = group / 8 * 64 + group % 4 * 16;
            int highStart = 128 + group / 8 * 32 + group % 2 * 16;
            int lo = group / 4 % 2 * 4, hi = group / 2 % 4 * 2;
            for (int i = 0; i < 16; ++i)
            {
                int q = (input[lowStart + i] >> lo & 15) | ((input[highStart + i] >> hi & 3) << 4);
                output[group * 16 + i] = scale * (q - 32);
            }
        }
    }
}
