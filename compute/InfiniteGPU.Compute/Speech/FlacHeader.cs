using System.Buffers.Binary;

namespace InfiniteGPU.Compute.Speech;

/// <summary>Read only the native FLAC marker and STREAMINFO for an upload quote.
/// The isolated decoder verifies every frame and its checksum before completion.</summary>
public static class FlacHeader
{
    // At most eight 32-bit planes and interleaved output. For 32-bit stereo, two
    // 32-bit planes plus one 64-bit side plane remain below the eight-channel case.
    private const int Channels = 8, MaxBlock = ushort.MaxValue;
    public const long DecoderBufferBytes = (32L << 10) + 2L * MaxBlock * Channels * sizeof(int)
        + 32 * sizeof(int) + 256 * (sizeof(ushort) + sizeof(byte)) + 16;

    public static bool Recognized(ReadOnlySpan<byte> prefix) =>
        prefix.StartsWith("fLaC"u8) || prefix.StartsWith("ID3"u8);

    public static AudioProbeResult Probe(ReadOnlySpan<byte> prefix, long length, out WaveHeader decoded)
    {
        decoded = default;
        const int streamInfo = 4 + 4 + 34;
        if (length <= streamInfo || prefix.Length > length) return AudioProbeResult.Invalid;
        if (prefix.Length < 4) return AudioProbeResult.Incomplete;
        if (prefix.StartsWith("ID3"u8))
        {
            if (prefix.Length < 10) return AudioProbeResult.Incomplete;
            int size = 0;
            foreach (byte value in prefix[6..10])
            {
                if (value >= 128) return AudioProbeResult.Invalid;
                size = (size << 7) + value;
            }
            int offset = size + ((prefix[5] & 16) != 0 ? 20 : 10);
            if (length <= offset + streamInfo) return AudioProbeResult.Invalid;
            if (prefix.Length < offset + 4) return AudioProbeResult.Incomplete;
            prefix = prefix[offset..];
            length -= offset;
        }
        if (!prefix.StartsWith("fLaC"u8)) return AudioProbeResult.Invalid;
        if (prefix.Length < streamInfo) return AudioProbeResult.Incomplete;
        if ((BinaryPrimitives.ReadUInt32BigEndian(prefix[4..]) & 0x7fff_ffffU) != 34)
            return AudioProbeResult.Invalid;
        int minimum = BinaryPrimitives.ReadUInt16BigEndian(prefix[8..]);
        int maximum = BinaryPrimitives.ReadUInt16BigEndian(prefix[10..]);
        ulong dimensions = BinaryPrimitives.ReadUInt64BigEndian(prefix[18..]);
        int rate = (int)(dimensions >> 44);
        int channels = 1 + (int)(dimensions >> 41 & 7);
        int bits = 1 + (int)(dimensions >> 36 & 31);
        long frames = (long)(dimensions & 0xf_ffff_ffffUL);
        if (minimum < 16 || maximum < minimum || rate == 0 || bits < 4 || frames > Array.MaxLength)
            return AudioProbeResult.Invalid;
        // A probe that stops in optional tags can still measure STREAMINFO. Reject
        // broken lengths, duplicate stream information and reserved types when visible.
        bool last = (prefix[4] & 128) != 0;
        long cursor = streamInfo;
        while (!last)
        {
            if (cursor > length - 4) return AudioProbeResult.Invalid;
            if (cursor > prefix.Length - 4) break;
            uint item = BinaryPrimitives.ReadUInt32BigEndian(prefix[(int)cursor..]);
            if (((item >> 24) & 127) is 0 or 127) return AudioProbeResult.Invalid;
            last = (item >> 31) != 0;
            cursor += 4 + (item & 0x00ff_ffff);
        }
        if (cursor > length - 2 || last && cursor <= prefix.Length - 2 &&
            (BinaryPrimitives.ReadUInt16BigEndian(prefix[(int)cursor..]) & 0xfffe) != 0xfff8)
            return AudioProbeResult.Invalid;
        decoded = Samples(rate, channels, bits, (int)frames);
        return AudioProbeResult.Complete;
    }

    /// <summary>After sign and alignment conversion the shared PCM unpacker accepts whole bytes.</summary>
    public static WaveHeader Samples(int rate, int channels, int bits, int frames)
    {
        int bytes = (bits + 7) / 8;
        return new(WaveEncoding.Pcm, channels, rate, 8 * bytes, channels * bytes, 0, frames);
    }
}
