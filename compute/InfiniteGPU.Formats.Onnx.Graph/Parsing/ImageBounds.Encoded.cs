using System;
using System.Buffers.Binary;
using System.IO;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Only the dimensions survive admission. An invalid stream has an empty image under ONNX v20.</summary>
internal readonly record struct RasterExtent(int Width, int Height)
{
    internal long Pixels => (long)Width * Height;
    internal bool Empty => Width == 0;
}

internal static partial class ImageBounds
{
    internal const int MaxSide = 32768;
    internal const int MaxPixels = 16_000_000;
    private const int MaxHeader = 4 << 20;

    // Called only for an explicitly bound ImageDecoder operand. No codec or filesystem access.
    internal static RasterExtent Encoded(ReadOnlySpan<byte> data)
    {
        try
        {
            var (width, height) = Inspect(data);
            if (width <= 0 || height <= 0) return default;
            if (width > MaxSide || height > MaxSide || (long)width * height > MaxPixels)
                throw new InsufficientMemoryException("Decoded ONNX image dimensions exceed the worker limit.");
            return new(width, height);
        }
        catch (InvalidDataException) { return default; }
    }

    private static (int Width, int Height) Inspect(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 'P' && data[1] is >= (byte)'1' and <= (byte)'6')
            return Portable(data, out _, out _);
        if (data.Length < 30) throw Invalid();
        if (data[0] == 255 && data[1] == 216) return Jpeg(data, MaxHeader);
        if (data.StartsWith("BM"u8)) return Bitmap(data);
        if (data[0] == 137 && data[1..8].SequenceEqual("PNG\r\n\x1a\n"u8))
        {
            if (data.Length < 33 || Big(data[8..]) != 13) throw Invalid();
            return Size(data, "png");
        }
        if (data.StartsWith("II"u8) || data.StartsWith("MM"u8)) return Tiff(data, bounded: true);
        if (data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8))
            return WebPFrame(data);
        if (Big(data) == 12 && data[4..8].SequenceEqual("jP  "u8)) return Jpeg2000(data);
        if (Big(data) == 0xff4fff51) return Codestream(data);
        throw Invalid();
    }

    private static (int Width, int Height) WebPFrame(ReadOnlySpan<byte> data)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != data.Length - 8) throw Invalid();
        var header = WebP(data);
        if (!data[12..16].SequenceEqual("VP8X"u8)) return header;
        // A VP8X canvas cannot stand in for the actual frame size.
        if ((data[20] & 2) != 0 || BinaryPrimitives.ReadUInt32LittleEndian(data[16..]) != 10)
            throw Invalid();
        int at = 30;
        for (int n = 0; n < 4096 && at <= data.Length - 8 && at < MaxHeader; n++)
        {
            var tag = data.Slice(at, 4);
            uint bytes = BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 4)..]);
            if (bytes > data.Length - at - 8) throw Invalid();
            if (tag.SequenceEqual("VP8 "u8) || tag.SequenceEqual("VP8L"u8))
            {
                if (bytes < (tag[3] == 'L' ? 5 : 10) || WebP(data[(at - 12)..]) != header) throw Invalid();
                return header;
            }
            at = checked(at + 8 + (int)(bytes + (bytes & 1)));
        }
        throw Invalid();
    }

    private static uint Big(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32BigEndian(data);
}
