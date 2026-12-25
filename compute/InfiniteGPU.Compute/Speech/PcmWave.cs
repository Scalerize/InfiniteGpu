using System.Buffers.Binary;

namespace InfiniteGPU.Compute.Speech;

/// <summary>Canonical mono signed 16-bit PCM contract for assembling independently computed passages.</summary>
public static class PcmWave
{
    public const int HeaderSize = 44;

    public static void WriteHeader(Span<byte> destination, int rate, int bytes)
    {
        if (rate <= 0 || bytes < 0 || (bytes & 1) != 0) throw new InvalidDataException("Invalid PCM parameters.");
        "RIFF"u8.CopyTo(destination);
        BinaryPrimitives.WriteInt32LittleEndian(destination[4..], checked(bytes + 36));
        "WAVEfmt "u8.CopyTo(destination[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(destination[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(destination[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(destination[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(destination[24..], rate);
        BinaryPrimitives.WriteInt32LittleEndian(destination[28..], checked(rate * 2));
        BinaryPrimitives.WriteInt16LittleEndian(destination[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(destination[34..], 16);
        "data"u8.CopyTo(destination[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(destination[40..], bytes);
    }

    public static int ReadRate(ReadOnlySpan<byte> header, long fileBytes)
    {
        if (header.Length < HeaderSize || fileBytes <= HeaderSize) throw new InvalidDataException("Missing PCM samples.");
        int rate = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
        Span<byte> expected = stackalloc byte[HeaderSize];
        WriteHeader(expected, rate, checked((int)(fileBytes - HeaderSize)));
        if (!header[..HeaderSize].SequenceEqual(expected)) throw new InvalidDataException("Unexpected PCM header.");
        return rate;
    }
}
