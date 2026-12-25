using System.Buffers.Binary;

namespace InfiniteGPU.Backend.Features.Templates.Domain;

/// <summary>Reads dimensions only. A short or unfamiliar header falls back to the full input budget.
/// No media codec runs in the API. The isolated worker checks the decoded dimensions again.</summary>
internal static class ImageHeader
{
    internal static SourceResolution Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 24 && bytes[0] == 137 && bytes[1..8].SequenceEqual("PNG\r\n\x1a\n"u8) &&
            bytes[8..16].SequenceEqual("\0\0\0\rIHDR"u8))
            return SourceResolution.From(BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]), BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]));
        if (bytes.Length >= 2 && bytes[0] == 255 && bytes[1] == 216) return Jpeg(bytes[2..]);
        if (bytes.Length >= 30 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8))
            return WebP(bytes[12..]);
        return default;
    }

    private static SourceResolution Jpeg(ReadOnlySpan<byte> bytes)
    {
        while (bytes.Length >= 4 && bytes[0] == 255)
        {
            bytes = bytes[1..];
            if (bytes[0] == 255) continue;
            int marker = bytes[0];
            if (marker is 0 or 0xda or 0xd9) break;
            bytes = bytes[1..];
            if (marker is 1 or >= 0xd0 and <= 0xd8) continue;
            int size = BinaryPrimitives.ReadUInt16BigEndian(bytes);
            if (size < 2 || size > bytes.Length) break;
            if (size >= 8 && marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
                return SourceResolution.From(BinaryPrimitives.ReadUInt16BigEndian(bytes[5..]), BinaryPrimitives.ReadUInt16BigEndian(bytes[3..]));
            bytes = bytes[size..];
        }
        return default;
    }

    private static SourceResolution WebP(ReadOnlySpan<byte> chunk)
    {
        var data = chunk[8..];
        if (chunk.StartsWith("VP8X"u8))
            return SourceResolution.From(1 + Little24(data[4..]), 1 + Little24(data[7..]));
        if (chunk.StartsWith("VP8L"u8) && data[0] == 0x2f)
        {
            uint packed = BinaryPrimitives.ReadUInt32LittleEndian(data[1..]);
            return SourceResolution.From(1 + (packed & 0x3fff), 1 + (packed >> 14 & 0x3fff));
        }
        if (chunk.StartsWith("VP8 "u8) && data[3] == 0x9d && data[4] == 1 && data[5] == 0x2a)
            return SourceResolution.From(BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) & 0x3fffu,
                BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) & 0x3fffu);
        return default;

        static uint Little24(ReadOnlySpan<byte> b) => (uint)(b[0] | b[1] << 8 | b[2] << 16);
    }
}
