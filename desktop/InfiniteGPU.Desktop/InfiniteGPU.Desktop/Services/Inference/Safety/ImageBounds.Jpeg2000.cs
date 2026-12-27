using System;
using System.Buffers.Binary;

namespace InfiniteGPU.Desktop.Services.Inference;

internal static partial class ImageBounds
{
    // JPEG 2000 Part 1. Check both the JP2 container and the mandatory SIZ marker.
    // Codecs allocate from the codestream grid, independently of the outer ihdr box.
    private static (int Width, int Height) Jpeg2000(ReadOnlySpan<byte> data)
    {
        if (Big(data[8..]) != 0x0d0a870a) throw Invalid();
        int at = 12;
        ReadOnlySpan<byte> header = default;
        for (int n = 0; n < 4096 && at <= data.Length - 8 && at <= MaxHeader; n++)
        {
            var box = data[at..];
            uint size = Big(box);
            if (size == 0) size = (uint)box.Length;
            if (size < 8 || size > box.Length) throw Invalid();
            var tag = box[4..8];
            var content = box[8..(int)size];
            if (tag.SequenceEqual("jp2h"u8))
            {
                if (!header.IsEmpty || content.Length < 22 || Big(content) != 22 ||
                    !content[4..8].SequenceEqual("ihdr"u8)) throw Invalid();
                header = content[8..22];
            }
            if (tag.SequenceEqual("jp2c"u8))
            {
                if (header.IsEmpty) throw Invalid();
                var (width, height) = Codestream(content);
                if (Big(header) != height || Big(header[4..]) != width ||
                    Word(header[8..]) != Word(content[40..])) throw Invalid();
                return (width, height);
            }
            at += (int)size;
        }
        throw Invalid();
    }

    private static (int Width, int Height) Codestream(ReadOnlySpan<byte> data)
    {
        if (data.Length < 45 || Big(data) != 0xff4fff51) throw Invalid();
        int components = Word(data[40..]);
        if (components is < 1 or > 4 || data.Length < 42 + components * 3 ||
            Word(data[4..]) != 38 + 3 * components) throw Invalid();
        uint right = Big(data[8..]), bottom = Big(data[12..]);
        uint left = Big(data[16..]), top = Big(data[20..]);
        uint across = Big(data[24..]), down = Big(data[28..]);
        uint x = Big(data[32..]), y = Big(data[36..]);
        if (left >= right || top >= bottom || x > left || y > top ||
            across == 0 || down == 0 || left - x >= across || top - y >= down) throw Invalid();
        if (right > int.MaxValue || bottom > int.MaxValue || across > MaxSide || down > MaxSide ||
            ((right - x - 1L) / across + 1) * ((bottom - y - 1L) / down + 1) > 4096)
            throw new InsufficientMemoryException("The JPEG 2000 tile grid exceeds the image budget.");
        for (int i = 42; i < 42 + components * 3; i += 3)
            if (data[i] > 15 || data[i + 1] == 0 || data[i + 2] == 0) throw Invalid();
        return ((int)(right - left), (int)(bottom - top));
    }

    private static ushort Word(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt16BigEndian(data);
}
