using System.Buffers.Binary;

namespace InfiniteGPU.Backend.Features.Templates.Domain;

/// <summary>Bounded container metadata only. For MP4 files with media before the index, skip
/// directly to the following box instead of downloading or scanning the compressed frames.</summary>
internal static class VideoHeader
{
    internal static SourceResolution Read(ReadOnlySpan<byte> prefix, out long next)
    {
        next = 0;
        if (prefix.Length < 12) return default;
        if (prefix[4..8].SequenceEqual("ftyp"u8)) return Movie(prefix, out next);
        if (BinaryPrimitives.ReadUInt32BigEndian(prefix) == 0x1a45dfa3) return Matroska(prefix);
        if (prefix.StartsWith("RIFF"u8) && prefix[8..12].SequenceEqual("AVI "u8) &&
            prefix.Length >= 72 && prefix[12..16].SequenceEqual("LIST"u8) &&
            prefix[20..28].SequenceEqual("hdrlavih"u8))
            return SourceResolution.From(BinaryPrimitives.ReadUInt32LittleEndian(prefix[64..]),
                BinaryPrimitives.ReadUInt32LittleEndian(prefix[68..]));
        return default;
    }

    internal static SourceResolution Movie(ReadOnlySpan<byte> bytes, out long next)
    {
        next = 0;
        int offset = 0;
        while (Box(bytes[offset..], out var type, out var contents, out long size))
        {
            if (type.SequenceEqual("moov"u8)) return MovieTracks(contents);
            if (size > bytes.Length - offset)
            {
                if (size <= long.MaxValue - offset) next = offset + size;
                break;
            }
            offset += (int)size;
        }
        return default;
    }

    private static SourceResolution MovieTracks(ReadOnlySpan<byte> movie)
    {
        SourceResolution resolution = default;
        while (Box(movie, out var type, out var track, out long size))
        {
            if (type.SequenceEqual("trak"u8))
            {
                var media = Child(track, "mdia"u8);
                var handler = Child(media, "hdlr"u8);
                if (handler.Length >= 12 && handler[8..12].SequenceEqual("vide"u8))
                {
                    var table = Child(Child(media, "minf"u8), "stbl"u8);
                    var samples = Child(table, "stsd"u8);
                    if (samples.Length >= 8 && Box(samples[8..], out _, out var entry, out _) && entry.Length >= 28)
                    {
                        var dimensions = SourceResolution.From(BinaryPrimitives.ReadUInt16BigEndian(entry[24..]),
                            BinaryPrimitives.ReadUInt16BigEndian(entry[26..]));
                        if (resolution != default && resolution != dimensions) return default;
                        resolution = dimensions;
                    }
                }
            }
            if (size >= movie.Length) break;
            movie = movie[(int)size..];
        }
        return resolution;
    }

    private static ReadOnlySpan<byte> Child(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> name)
    {
        while (Box(bytes, out var kind, out var data, out long size))
        {
            if (kind.SequenceEqual(name)) return data;
            if (size >= bytes.Length) break;
            bytes = bytes[(int)size..];
        }
        return [];
    }

    private static bool Box(ReadOnlySpan<byte> input, out ReadOnlySpan<byte> type,
        out ReadOnlySpan<byte> contents, out long size)
    {
        type = contents = default;
        size = 0;
        if (input.Length < 8) return false;
        int header = 8;
        size = BinaryPrimitives.ReadUInt32BigEndian(input);
        if (size == 1)
        {
            header = 16;
            if (input.Length < header) return false;
            size = BinaryPrimitives.ReadInt64BigEndian(input[8..]);
        }
        if (size < header) return false;
        type = input[4..8];
        contents = input[header..(int)Math.Min(input.Length, size)];
        return true;
    }

    private static SourceResolution Matroska(ReadOnlySpan<byte> bytes)
    {
        var tracks = Element(Element(bytes, 0x18538067), 0x1654ae6b);
        while (ReadElement(tracks, out var type, out var track, out int used))
        {
            tracks = tracks[used..];
            if (type != 0xae) continue;
            var video = Element(track, 0xe0);
            if (video.IsEmpty) continue;
            return SourceResolution.From(Unsigned(Element(video, 0xb0)), Unsigned(Element(video, 0xba)));
        }
        return default;

        static uint Unsigned(ReadOnlySpan<byte> data)
        {
            if (data.Length > sizeof(uint)) return 0;
            uint value = 0;
            foreach (byte b in data) value = value << 8 | b;
            return value;
        }
    }

    private static ReadOnlySpan<byte> Element(ReadOnlySpan<byte> input, uint tag)
    {
        while (ReadElement(input, out var id, out var value, out int used))
        {
            if (id == tag) return value;
            input = input[used..];
        }
        return [];
    }

    private static bool ReadElement(ReadOnlySpan<byte> input, out ulong id, out ReadOnlySpan<byte> value, out int used)
    {
        used = input.Length;
        value = [];
        if (!Integer(ref input, true, out id) || !Integer(ref input, false, out var size)) return false;
        int take = (int)Math.Min(size, (ulong)input.Length);
        value = input[..take];
        used -= input.Length - take;
        return true;
    }

    private static bool Integer(ref ReadOnlySpan<byte> input, bool tag, out ulong value)
    {
        value = 0;
        if (input.IsEmpty || input[0] == 0) return false;
        int count = 1 + byte.LeadingZeroCount(input[0]);
        if (count > input.Length || tag && count > 4) return false;
        value = tag ? input[0] : (uint)(input[0] & (255 >> count));
        for (int i = 1; i < count; ++i) value = value << 8 | input[i];
        input = input[count..];
        return true;
    }
}
