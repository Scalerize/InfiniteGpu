using System.Buffers.Binary;
using System.Numerics;

namespace InfiniteGPU.Compute.Speech;

public enum AudioProbeResult { Incomplete, Invalid, Complete }

public enum WaveEncoding { Pcm = 1, Float = 3, ALaw = 6, MuLaw = 7 }

/// <summary>One fixed-width WAVE source. The admission probe and the isolated reader share this parser.</summary>
public readonly record struct WaveHeader(WaveEncoding Encoding, int Channels, int SampleRate, int Bits,
    int FrameBytes, int Offset, int Frames)
{
    // WAVEFORMATEXTENSIBLE uses the format tag as Data1 in the base KS audio subtype GUID.
    private static ReadOnlySpan<byte> Subtype => [0, 0, 0x10, 0, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71];

    public static bool TryRead(ReadOnlySpan<byte> prefix, long length, out WaveHeader header,
        CancellationToken ct = default) =>
        Probe(prefix, length, out header, ct) == AudioProbeResult.Complete;

    public static AudioProbeResult Probe(ReadOnlySpan<byte> prefix, long length, out WaveHeader header,
        CancellationToken ct = default) => Probe(prefix, null, length, out header, ct);

    public static bool TryRead(Stream source, out WaveHeader header, CancellationToken ct = default) =>
        Probe(default, source, source.Length, out header, ct) == AudioProbeResult.Complete;

    // Probe and worker use the same chunk walker. A seek skips sample data and unneeded metadata.
    private static AudioProbeResult Probe(ReadOnlySpan<byte> prefix, Stream? source, long length, out WaveHeader header,
        CancellationToken ct)
    {
        header = default;
        if (length is < PcmWave.HeaderSize or > int.MaxValue || prefix.Length > length) return AudioProbeResult.Invalid;
        int available = source == null ? prefix.Length : (int)length;
        if (available < 12) return AudioProbeResult.Incomplete;
        Span<byte> chunk = stackalloc byte[12], format = stackalloc byte[40];
        Read(prefix, source, 0, chunk);
        if (!chunk[..4].SequenceEqual("RIFF"u8) || !chunk[8..].SequenceEqual("WAVE"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]) != length - 8) return AudioProbeResult.Invalid;

        bool formatted = false, partial = false;
        int offset = 0, bytes = 0;
        for (long cursor = 12; cursor < length;)
        {
            ct.ThrowIfCancellationRequested();
            if (cursor > length - 8) return AudioProbeResult.Invalid;
            if (cursor > available - 8)
            {
                partial = true;
                break;
            }
            int position = (int)cursor;
            Read(prefix, source, position, chunk[..8]);
            var kind = chunk[..4];
            int size = BinaryPrimitives.ReadInt32LittleEndian(chunk[4..]);
            position += 8;
            if (size < 0 || size > length - position) return AudioProbeResult.Invalid;
            if (kind.SequenceEqual("fmt "u8))
            {
                int required = Math.Min(size, format.Length);
                if (formatted || size < 16) return AudioProbeResult.Invalid;
                if (required > available - position) return AudioProbeResult.Incomplete;
                Read(prefix, source, position, format[..required]);
                formatted = true;
                if (BinaryPrimitives.ReadUInt16LittleEndian(format) == 65534)
                {
                    if (size < format.Length) return AudioProbeResult.Invalid;
                    int extra = BinaryPrimitives.ReadUInt16LittleEndian(format[16..]);
                    if (extra < 22 || extra > size - 18) return AudioProbeResult.Invalid;
                }
            }
            if (kind.SequenceEqual("data"u8))
            {
                if (offset != 0 || size == 0) return AudioProbeResult.Invalid;
                offset = position;
                bytes = size;
            }
            cursor = (long)position + size + size % 2;
        }
        if (!formatted) return partial ? AudioProbeResult.Incomplete : AudioProbeResult.Invalid;
        int tag = BinaryPrimitives.ReadUInt16LittleEndian(format);
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(format[2..]);
        int rate = BinaryPrimitives.ReadInt32LittleEndian(format[4..]);
        int frame = BinaryPrimitives.ReadUInt16LittleEndian(format[12..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(format[14..]);
        if (channels <= 0 || rate <= 0 || frame <= 0 || channels * (long)bits != 8L * frame ||
            bytes % frame != 0 || BinaryPrimitives.ReadUInt32LittleEndian(format[8..]) != (long)rate * frame) return AudioProbeResult.Invalid;
        if (tag == 65534)
        {
            tag = BinaryPrimitives.ReadInt32LittleEndian(format[24..]);
            int precision = BinaryPrimitives.ReadUInt16LittleEndian(format[18..]);
            uint mask = BinaryPrimitives.ReadUInt32LittleEndian(format[20..]);
            if (!format[28..40].SequenceEqual(Subtype) || mask != 0 && BitOperations.PopCount(mask) != channels ||
                precision > bits || tag == (int)WaveEncoding.Float && precision != 0 && precision != bits) return AudioProbeResult.Invalid;
        }
        var encoding = (WaveEncoding)tag;
        bool supported = encoding switch
        {
            WaveEncoding.Pcm => bits is 8 or 16 or 24 or 32,
            WaveEncoding.Float => bits is 32 or 64,
            WaveEncoding.ALaw or WaveEncoding.MuLaw => bits == 8,
            _ => false
        };
        if (!supported) return AudioProbeResult.Invalid;
        if (offset == 0) return partial ? AudioProbeResult.Incomplete : AudioProbeResult.Invalid;
        header = new(encoding, channels, rate, bits, frame, offset, bytes / frame);
        return AudioProbeResult.Complete;
    }

    private static void Read(ReadOnlySpan<byte> data, Stream? source, int offset, Span<byte> target)
    {
        if (source == null)
        {
            data.Slice(offset, target.Length).CopyTo(target);
            return;
        }
        if (source.Position != offset) source.Position = offset;
        source.ReadExactly(target);
    }
}
