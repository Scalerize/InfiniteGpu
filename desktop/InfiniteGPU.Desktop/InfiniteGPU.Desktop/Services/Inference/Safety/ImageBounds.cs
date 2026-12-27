using System;
using System.Buffers.Binary;
using System.IO;

namespace InfiniteGPU.Desktop.Services.Inference;

/// <summary>Bound the declared decoded footprint before handing compressed bytes to the native image decoder.</summary>
internal static partial class ImageBounds
{
    internal static (int Width, int Height) Read(ReadOnlySpan<byte> data, string format, int maxBytes)
    {
        if (data.Length < 30) throw Invalid();
        var (width, height) = Size(data, format);
        if (width <= 0 || height <= 0 || (long)width * height > maxBytes / (4 * sizeof(float)))
            throw TensorCodec.Oversize();
        return (width, height);
    }

    private static (int Width, int Height) Size(ReadOnlySpan<byte> data, string format) =>
        format switch
        {
            "png" or "apng" when data[0] == 137 && data[1..8].SequenceEqual("PNG\r\n\x1a\n"u8)
                && data[12..16].SequenceEqual("IHDR"u8) =>
                (BinaryPrimitives.ReadInt32BigEndian(data[16..]), BinaryPrimitives.ReadInt32BigEndian(data[20..])),
            "jpeg" or "jpg" when data[0] == 255 && data[1] == 216 => Jpeg(data),
            "bmp" when data.StartsWith("BM"u8) => Bitmap(data),
            "tif" or "tiff" when data.StartsWith("II"u8) || data.StartsWith("MM"u8) => Tiff(data),
            "webp" when data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8) => WebP(data),
            "gif" when data.StartsWith("GIF"u8) =>
                ((int)BinaryPrimitives.ReadUInt16LittleEndian(data[6..]), (int)BinaryPrimitives.ReadUInt16LittleEndian(data[8..])),
            _ => throw Invalid()
        };

    private static (int, int) Bitmap(ReadOnlySpan<byte> data)
    {
        int header = BinaryPrimitives.ReadInt32LittleEndian(data[14..]);
        if (header == 12)
            return (BinaryPrimitives.ReadUInt16LittleEndian(data[18..]), BinaryPrimitives.ReadUInt16LittleEndian(data[20..]));
        int height = BinaryPrimitives.ReadInt32LittleEndian(data[22..]);
        if (header < 40 || height == int.MinValue) throw Invalid();
        return (BinaryPrimitives.ReadInt32LittleEndian(data[18..]), Math.Abs(height));
    }

    private static (int, int) WebP(ReadOnlySpan<byte> data)
    {
        var tag = data[12..16];
        if (tag.SequenceEqual("VP8X"u8)) return (UInt24(data[24..]) + 1, UInt24(data[27..]) + 1);
        if (tag.SequenceEqual("VP8L"u8) && data[20] == 0x2f)
        {
            int header = BinaryPrimitives.ReadInt32LittleEndian(data[21..]);
            return ((header & 0x3fff) + 1, ((header >> 14) & 0x3fff) + 1);
        }
        if (tag.SequenceEqual("VP8 "u8) && UInt24(data[23..]) == 0x2a019d)
            return (BinaryPrimitives.ReadUInt16LittleEndian(data[26..]) & 0x3fff,
                BinaryPrimitives.ReadUInt16LittleEndian(data[28..]) & 0x3fff);
        throw Invalid();

        static int UInt24(ReadOnlySpan<byte> b) => b[0] | (b[1] << 8) | (b[2] << 16);
    }

    private static (int, int) Jpeg(ReadOnlySpan<byte> data, int maxHeader = int.MaxValue)
    {
        int cursor = 2;
        while (cursor < data.Length && cursor < maxHeader)
        {
            if (data[cursor++] != 0xff) throw Invalid();
            while (cursor < data.Length && cursor < maxHeader && data[cursor] == 0xff) cursor++;
            if (cursor > data.Length - 3 || cursor >= maxHeader) throw Invalid();
            int marker = data[cursor++];
            if (marker is 0xd9 or 0xda) break;
            if (marker is 0x01 or >= 0xd0 and <= 0xd8) continue;
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[cursor..]);
            if (length < 2 || length > data.Length - cursor) throw Invalid();
            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
            {
                if (length < 8) throw Invalid();
                return (BinaryPrimitives.ReadUInt16BigEndian(data[(cursor + 5)..]),
                    BinaryPrimitives.ReadUInt16BigEndian(data[(cursor + 3)..]));
            }
            cursor += length;
        }
        throw Invalid();
    }

    private static (int, int) Tiff(ReadOnlySpan<byte> data, bool bounded = false)
    {
        bool little = data[0] == (byte)'I';
        if (Word(data[2..]) != 42) throw Invalid();
        int folder = Integer(data[4..]);
        if (folder < 8 || folder > data.Length - 2) throw Invalid();
        int count = Word(data[folder..]);
        if (count > (data.Length - folder - 2) / 12) throw Invalid();
        if (bounded && (folder > MaxHeader || count > 4096)) throw Invalid();
        int width = 0, height = 0;
        for (int i = 0; i < count; i++)
        {
            var entry = data.Slice(folder + 2 + i * 12, 12);
            int tag = Word(entry);
            if (bounded && tag is 322 or 323)
                throw new NotSupportedException("A tiled TIFF requires a separate tile memory limit.");
            if (bounded && tag is 258 or 277)
            {
                int samples = Integer(entry[4..]);
                if (Word(entry[2..]) != 3 || samples is < 1 or > 4 || tag == 277 && samples != 1)
                    throw Invalid();
                int start = samples > 2 ? Integer(entry[8..]) : folder + 2 + i * 12 + 8;
                if (start < 0 || start > data.Length - samples * 2) throw Invalid();
                for (int j = 0; j < samples; j++)
                {
                    int value = Word(data[(start + j * 2)..]);
                    if (value < 1 || value > (tag == 277 ? 4 : 16))
                        throw new NotSupportedException("A TIFF must use at most four channels of up to 16 bits each.");
                }
            }
            if (tag is not (256 or 257)) continue;
            if (Integer(entry[4..]) != 1) throw Invalid();
            int size = Word(entry[2..]) switch { 3 => Word(entry[8..]), 4 => Integer(entry[8..]), _ => throw Invalid() };
            if (tag == 256 && width == 0) width = size;
            else if (tag == 257 && height == 0) height = size;
            else throw Invalid();
        }
        return (width, height);

        int Word(ReadOnlySpan<byte> value) =>
            little ? BinaryPrimitives.ReadUInt16LittleEndian(value) : BinaryPrimitives.ReadUInt16BigEndian(value);
        int Integer(ReadOnlySpan<byte> value) =>
            little ? BinaryPrimitives.ReadInt32LittleEndian(value) : BinaryPrimitives.ReadInt32BigEndian(value);
    }

    private static InvalidDataException Invalid() => new("Unsupported or incomplete image header.");
}
