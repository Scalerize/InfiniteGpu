namespace InfiniteGPU.Compute.Models;

/// <summary>FITQ 1.0, complete 16×16 tile variant. Codebook constants and
/// layout follow Morrowmake's CC BY 4.0 specification and the Apache-2.0
/// ComfyUI-FITQ reference, a2bcf58d026b52ce99f8e5274bb274e9ca26464b.
/// The CPU reader decodes only the requested rows of a tile.</summary>
internal readonly record struct FitqCode(string Name, int Words, int Centre256, int Stride, int StateBits,
    int FineBits = 0, uint Multiplier = 0, uint Delta = 0)
{
    internal static FitqCode FromWords(int words) => words switch
    {
        16 => new("t2", 16, 32347, 8, 32),
        20 => new("t2p5", 20, 32347, 10, 32),
        24 => new("t3", 24, 32347, 12, 32),
        28 => new("t3p5", 28, 5376, 6, 24, 2, 1, 4),
        32 => new("t4", 32, 7296, 8, 32, 2, 1, 4),
        40 => new("t5", 40, 29312, 8, 32, 3, 4, 7),
        48 => new("t6", 48, 28800, 8, 32, 4, 4, 3),
        _ => throw new NotSupportedException("Unknown FITQ tile size.")
    };

    private static ReadOnlySpan<uint> Basic => [0x229c08b7, 0x1721c301, 0x1cbe79b1, 0xef93fded];
    private static ReadOnlySpan<uint> First => [0xa4b0a0d3, 0x56a38bfb, 0x67bc822d, 0xed744423];
    private static ReadOnlySpan<uint> Second => [0xca260199, 0xe0a3bae7, 0x30541ca5, 0x6764aa37];
    private const uint Nibbles = 0x0f0f0f0f;

    internal void Row(ReadOnlySpan<uint> tile, int row, float unit, float scale, Span<float> target)
    {
        int ring = 2 * Stride;
        float centre = Centre256 / 256f;
        for (int phase = 0; phase < 4; ++phase)
        {
            int step = 4 * row + phase;
            int bit = ((step + 1) * Stride + ring * 32 - StateBits) % (ring * 32);
            int word = bit / 32, shift = bit % 32;
            uint state = tile[word] << shift;
            if (shift != 0) state |= tile[(word + 1) % ring] >> (32 - shift);
            state >>= 32 - StateBits;
            uint four = Decode(state, phase, tile[ring..], step);
            for (int i = 0; i < 4; ++i)
            {
                target[phase * 4 + i] = ((four & 255) - centre) * unit * scale;
                four >>= 8;
            }
        }
    }

    private uint Decode(uint state, int phase, ReadOnlySpan<uint> fine, int step)
    {
        unchecked
        {
            if (FineBits == 0)
            {
                uint value = state * Basic[phase];
                return value + (value & 0x87878787) * 17;
            }
            uint raw = state * First[phase];
            uint coarse = (raw & Nibbles) + ((raw >> 4) & Nibbles);
            if (StateBits == 32) coarse += (state * Second[phase]) & Nibbles;
            return Multiplier * coarse + Delta * Fine(fine, step);
        }
    }

    private uint Fine(ReadOnlySpan<uint> words, int step)
    {
        if (FineBits == 2) return words[step / 4] >> (2 * (step % 4)) & 0x03030303;
        if (FineBits == 4) return words[step / 2] >> (4 * (step % 2)) & Nibbles;
        int offset = 3 * (step / 8);
        return (step % 8) switch
        {
            6 => (words[offset] >> 6 & 0x03030303) | (words[offset + 1] >> 4 & 0x04040404),
            7 => (words[offset + 1] >> 7 & 0x01010101) | (words[offset + 2] >> 5 & 0x06060606),
            int local => words[offset + local / 2] >> (3 * (local % 2)) & 0x07070707
        };
    }
}
