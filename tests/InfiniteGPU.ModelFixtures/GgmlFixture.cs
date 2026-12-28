using System.Buffers.Binary;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.HubTests;

internal static partial class GgmlFixture
{
    internal static void WriteHalf(Span<byte> target, float value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(target, BitConverter.HalfToUInt16Bits((Half)value));

    // Build the original coefficients first, then pack their codes. Neither decoder supplies
    // the expected values. Byte offsets come from the GGML block layouts.
    internal static void Pack(GgmlType type, Random random, Span<byte> data, Span<float> expected)
    {
        // Random half scales retain more than eight bits of precision so reduced-precision
        // training also exercises rounding of the reconstructed coefficients.
        float d = (float)(Half)(random.Next(1024, 8192) / 8388608f);
        float m = (float)(Half)(random.Next(1024, 8192) / 1048576f);
        switch (type)
        {
            case GgmlType.IQ1_S or GgmlType.IQ1_M or GgmlType.IQ2_XXS or GgmlType.IQ2_XS
                or GgmlType.IQ2_S or GgmlType.IQ3_XXS or GgmlType.IQ3_S:
                PackImportance(type, data, expected, random, d);
                break;
            case GgmlType.Q1_0 or GgmlType.Q2_0 or GgmlType.TQ2_0:
                PackBinaryCodes(type, data, expected, random, d);
                break;
            case GgmlType.TQ1_0 or GgmlType.PTQ1_0:
                PackTrits(data, expected, random, d);
                break;
            case GgmlType.IQ4_NL or GgmlType.IQ4_XS:
                PackNonlinear(data, expected, random, d);
                break;
            case GgmlType.Q2_K or GgmlType.Q3_K:
                PackSmallK(data, expected, random, type == GgmlType.Q3_K, d, m);
                break;
            case GgmlType.Q4_K or GgmlType.Q5_K:
                PackMediumK(data, expected, random, type == GgmlType.Q5_K, d, m);
                break;
            case GgmlType.Q6_K:
                PackSixK(data, expected, random, d);
                break;
            case GgmlType.MxFp4 or GgmlType.NvFp4:
                PackFourBit(data, expected, random, type == GgmlType.NvFp4);
                break;
            case GgmlType.Q8_K:
                BinaryPrimitives.WriteSingleLittleEndian(data, d);
                for (int i = 0; i < expected.Length; i++)
                {
                    int q = random.Next(-128, 128);
                    expected[i] = d * q;
                    data[4 + i] = unchecked((byte)q);
                }
                random.NextBytes(data[260..]); // Cached sums never affect dequantization.
                break;
            case GgmlType.Q4_0 or GgmlType.Q4_1 or GgmlType.Q5_0 or GgmlType.Q5_1 or GgmlType.Q8_0 or GgmlType.Q8_1:
                PackLegacy(type, data, expected, random, d, -m);
                break;
            default:
                throw new NotSupportedException($"No independent block fixture for {type}.");
        }
    }

    private static void PackLegacy(GgmlType type, Span<byte> data, Span<float> expected, Random random, float d, float m)
    {
        int bits = type is GgmlType.Q4_0 or GgmlType.Q4_1 ? 4 : type is GgmlType.Q5_0 or GgmlType.Q5_1 ? 5 : 8;
        bool affine = type is GgmlType.Q4_1 or GgmlType.Q5_1;
        WriteHalf(data, d);
        if (affine || type == GgmlType.Q8_1) WriteHalf(data[2..], m);
        for (int i = 0; i < 32; i++)
        {
            int value = random.Next(1 << bits);
            int q = affine ? value : value - (1 << (bits - 1));
            expected[i] = d * q + (affine ? m : 0);
            if (bits == 8) data[data.Length - 32 + i] = unchecked((byte)q);
            else
            {
                data[data.Length - 16 + i % 16] |= (byte)((value % 16) << (i / 16 * 4));
                if (value >= 16) data[(affine ? 4 : 2) + i / 8] |= (byte)(1 << (i % 8));
            }
        }
    }

    private static void PackSmallK(Span<byte> data, Span<float> expected, Random random, bool signed, float d, float m)
    {
        WriteHalf(data[(signed ? 108 : 80)..], d);
        if (!signed) WriteHalf(data[82..], m);
        for (int g = 0; g < 16; ++g)
        {
            int scale = random.Next(signed ? 64 : 16);
            int min = signed ? 0 : random.Next(16);
            if (signed)
            {
                data[96 + g % 8] |= (byte)((scale % 16) << (4 * (g / 8)));
                data[104 + g % 4] |= (byte)((scale / 16) << (2 * (g / 4)));
                scale -= 32;
            }
            else data[g] = (byte)(scale + min * 16);
            for (int lane = 0; lane < 16; ++lane)
            {
                int i = g * 16 + lane;
                int q = signed ? random.Next(-4, 4) : random.Next(4);
                int at = (signed ? 32 : 16) + i / 128 * 32 + i % 32;
                data[at] |= (byte)((q & 3) << (i / 32 % 4 * 2));
                if (signed && q >= 0) data[i % 32] |= (byte)(1 << (i / 32));
                expected[i] = d * scale * q - m * min;
            }
        }
    }

    private static void PackMediumK(Span<byte> data, Span<float> expected, Random random, bool high, float d, float m)
    {
        WriteHalf(data, d);
        WriteHalf(data[2..], m);
        for (int g = 0; g < 8; ++g)
        {
            int scale = random.Next(64), min = random.Next(64);
            if (g < 4)
            {
                data[4 + g] = (byte)scale;
                data[8 + g] = (byte)min;
            }
            else
            {
                data[g] |= (byte)((scale / 16) * 64);
                data[g + 4] |= (byte)((min / 16) * 64);
                data[g + 8] = (byte)(scale % 16 + (min % 16) * 16);
            }
            for (int lane = 0; lane < 32; ++lane)
            {
                int q = random.Next(high ? 32 : 16);
                data[data.Length - 128 + g / 2 * 32 + lane] |= (byte)((q % 16) << (g % 2 * 4));
                if (q >= 16) data[16 + lane] |= (byte)(1 << g);
                expected[32 * g + lane] = d * scale * q - m * min;
            }
        }
    }

    private static void PackSixK(Span<byte> data, Span<float> expected, Random random, float d)
    {
        WriteHalf(data[208..], d);
        for (int g = 0; g < 16; ++g)
        {
            int scale = random.Next(-128, 128);
            data[192 + g] = unchecked((byte)scale);
            for (int j = 0; j < 16; j++)
            {
                int i = g * 16 + j, code = random.Next(64);
                data[i / 128 * 64 + i % 64] |= (byte)((code & 15) << (i / 64 % 2 * 4));
                data[128 + i / 128 * 32 + i % 32] |= (byte)((code >> 4) << (i / 32 % 4 * 2));
                expected[i] = d * scale * (code - 32);
            }
        }
    }

    internal static double FourBitScale(bool nv, int code)
    {
        if (!nv) return Math.Pow(2, code - 127);
        if (code < 8) return code / 512d;
        return (1 + code % 8 / 8d) * Math.Pow(2, code / 8 - 7);
    }

    private static void PackFourBit(Span<byte> data, Span<float> expected, Random random, bool nv)
    {
        int groups = nv ? 4 : 1, size = expected.Length / groups;
        for (int g = 0; g < groups; ++g)
        {
            data[g] = (byte)(nv ? random.Next(57) : random.Next(119, 128));
            double scale = FourBitScale(nv, data[g]);
            for (int lane = 0; lane < size; ++lane)
            {
                int code = (g + lane) % 16, exponent = code / 2 % 4;
                double magnitude = exponent == 0 ? code % 2 * .5 : (1 + (code % 2) * .5) * Math.Pow(2, exponent - 1);
                expected[g * size + lane] = (float)((code < 8 ? magnitude : -magnitude) * scale);
                int half = size / 2;
                data[groups + g * half + lane % half] |= (byte)(code << (lane / half * 4));
            }
        }
    }
}
