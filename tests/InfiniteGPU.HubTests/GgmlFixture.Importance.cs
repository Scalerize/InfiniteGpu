using System.Buffers.Binary;
using System.Numerics;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.HubTests;

internal static partial class GgmlFixture
{
    // Use the first four codewords from each upstream ggml table. Keeping the high
    // index bits zero makes this oracle independent of the runtime's lookup tables.
    // Independent digest tests cover arbitrary high index bits and codewords.
    private static void PackImportance(GgmlType type, Span<byte> data, Span<float> expected, Random random, float d)
    {
        data.Clear();
        if (type is GgmlType.IQ1_S or GgmlType.IQ1_M)
        {
            PackTernaryGrid(type == GgmlType.IQ1_M, data, expected, random, d);
            return;
        }

        WriteHalf(data, d);
        var body = data[2..];
        bool three = type is GgmlType.IQ3_S or GgmlType.IQ3_XXS;
        bool compact = type is GgmlType.IQ2_XXS or GgmlType.IQ3_XXS;
        bool parity = compact || type == GgmlType.IQ2_XS;
        ReadOnlySpan<byte> pairs = [8, 8, 43, 8, 25, 25, 8, 43];
        ReadOnlySpan<byte> triples = type == GgmlType.IQ3_S
            ? [1, 1, 3, 1, 5, 1, 11, 1] : [4, 4, 20, 4, 36, 4, 12, 12];
        for (int group = 0; group < 8; group++)
        {
            int low = random.Next(16);
            int high = compact || three ? low : random.Next(16);
            uint pattern = (uint)low << 28;
            if (type == GgmlType.IQ3_S) body[104 + group / 2] |= (byte)(low << (4 * (group % 2)));
            if (!compact && !three) body[body.Length - 8 + group] = (byte)(low + 16 * high);
            for (int slot = 0; slot < 4; slot++)
            {
                int row = group * 4 + slot;
                int a = random.Next(4), b = random.Next(4);
                int signs = random.Next(parity ? 128 : 256);
                if (three)
                {
                    body[2 * row] = (byte)a;
                    body[2 * row + 1] = (byte)b;
                }
                else if (type == GgmlType.IQ2_XS)
                    BinaryPrimitives.WriteUInt16LittleEndian(body[(2 * row)..], (ushort)(a + signs * 512));
                else body[compact ? group * 8 + slot : row] = (byte)a;
                if (compact) pattern |= (uint)signs << (7 * slot);
                if (!parity) body[(three ? 72 : 32) + row] = (byte)signs;

                if (parity && BitOperations.PopCount((uint)signs) % 2 != 0) signs += 128;
                float scale = d * (1 + 2 * (slot < 2 ? low : high)) /
                    (type == GgmlType.IQ3_S ? 1 : three ? 4 : 8);
                for (int i = 0; i < 8; i++)
                {
                    int value = three
                        ? i % 4 < 2 ? triples[2 * (i < 4 ? a : b) + i % 4] : triples[0]
                        : i < 2 ? pairs[2 * a + i] : pairs[0];
                    expected[8 * row + i] = scale * (((signs >> i) & 1) == 0 ? value : -value);
                }
            }
            if (compact)
                BinaryPrimitives.WriteUInt32LittleEndian(body[(three ? 64 + group * 4 : group * 8 + 4)..], pattern);
        }
    }

    private static void PackTernaryGrid(bool medium, Span<byte> data, Span<float> expected, Random random, float d)
    {
        ReadOnlySpan<sbyte> grid = [-1, -1, 1, -1, 0, 0, -1, 1];
        if (medium)
        {
            int bits = BitConverter.HalfToUInt16Bits((Half)d);
            for (int i = 0; i < 4; i++) data[49 + 2 * i] = (byte)((bits >> (4 * i) & 15) << 4);
        }
        else WriteHalf(data, d);
        for (int group = 0; group < 8; group++)
        {
            int lo = random.Next(8), hi = medium ? random.Next(8) : lo;
            int sign = random.Next(2);
            if (medium)
            {
                var field = data[(48 + 2 * (group / 2))..];
                int local = (lo + hi * 8) << (6 * (group % 2));
                BinaryPrimitives.WriteUInt16LittleEndian(field, (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(field) | local));
            }
            else data[35 + 2 * group] = (byte)((lo + 8 * sign) << 4);
            for (int slot = 0; slot < 4; slot++)
            {
                int index = random.Next(4), row = group * 4 + slot;
                data[(medium ? 0 : 2) + row] = (byte)index;
                if (medium)
                {
                    sign = random.Next(2);
                    data[32 + row / 2] |= (byte)(sign << (3 + 4 * (row % 2)));
                }
                float scale = d * (1 + 2 * (slot < 2 ? lo : hi));
                for (int i = 0; i < 8; i++)
                    expected[row * 8 + i] = scale * ((i < 2 ? grid[2 * index + i] : -1) + (sign == 1 ? -.125f : .125f));
            }
        }
    }
}
