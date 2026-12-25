using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace InfiniteGPU.Compute.Models;

internal static partial class GgmlQuantization
{
    internal static ReadOnlySpan<sbyte> NonlinearValues =>
        [-127, -104, -83, -65, -49, -35, -22, -10, 1, 13, 25, 38, 53, 69, 89, 113];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int NonlinearScale(ReadOnlySpan<byte> block, int group)
    {
        int upper = BinaryPrimitives.ReadUInt16LittleEndian(block[2..]) >> (group * 2);
        int lower = block[4 + group / 2] >> ((group & 1) * 4);
        return ((upper & 3) * 16 + (lower & 15)) - 32;
    }

    private static void Nonlinear(ReadOnlySpan<byte> input, Span<float> output)
    {
        float step = Half(input);
        bool grouped = output.Length == 256;
        var codes = input[(grouped ? 8 : 2)..];
        var values = NonlinearValues;
        for (int first = 0; first < output.Length; first += 32, codes = codes[16..])
        {
            float scale = grouped ? step * NonlinearScale(input, first / 32) : step;
            for (int j = 0; j < 16; ++j)
            {
                output[first + j] = values[codes[j] & 15] * scale;
                output[first + 16 + j] = values[codes[j] >> 4] * scale;
            }
        }
    }

    private static void BinaryCodes(ReadOnlySpan<byte> input, Span<float> output, bool binary)
    {
        float d = Half(input);
        var codes = input[2..];
        if (binary)
            for (int i = 0; i < output.Length; i++)
                output[i] = (codes[i >> 3] & 1 << (i & 7)) == 0 ? -d : d;
        else
            for (int i = 0; i < output.Length; i++)
                output[i] = ((codes[i >> 2] >> (2 * (i & 3)) & 3) - 1) * d;
    }

    private static void TwoBitPlanes(ReadOnlySpan<byte> input, Span<float> output)
    {
        float d = Half(input[^2..]);
        for (int first = 0; first < output.Length; first += 128, input = input[32..])
            for (int plane = 0; plane < 4; plane++)
                for (int j = 0; j < 32; j++)
                    output[first + 32 * plane + j] = ((input[j] >> (2 * plane) & 3) - 1) * d;
    }

    // Each byte holds five base-three digits. The final group uses four.
    // GGML stores the planes of a group together, with a shorter group at the tail.
    private static void TritPlanes(ReadOnlySpan<byte> input, Span<float> output)
    {
        float scale = Half(input[^2..]);
        int tail = output.Length / 64;
        TritGroup(input[..(tail * 8)], output, 5, scale);
        TritGroup(input.Slice(tail * 8, tail * 4), output[(tail * 40)..], 5, scale);
        TritGroup(input.Slice(tail * 12, tail), output[(tail * 60)..], 4, scale);
    }

    private static void TritGroup(ReadOnlySpan<byte> group, Span<float> output, int digits, float scale)
    {
        for (int plane = 0, power = 1; plane < digits; plane++, power *= 3)
        {
            for (int j = 0; j < group.Length; j++)
            {
                int fraction = group[j] * power & 255;
                output[j] = ((fraction * 3 >> 8) - 1) * scale;
            }
            output = output[group.Length..];
        }
    }
}
