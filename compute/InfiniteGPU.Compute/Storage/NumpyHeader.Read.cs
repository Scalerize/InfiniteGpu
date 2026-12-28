using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace InfiniteGPU.Compute.Storage;

public static partial class NumpyHeader
{
    private static readonly Regex Header = new(
        @"'descr'\s*:\s*'(?<type>[^']+)'[^']*'fortran_order'\s*:\s*False[^']*'shape'\s*:\s*\((?<shape>[^)]*)\)",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    public static bool IsNpy(ReadOnlySpan<byte> payload) =>
        payload.Length >= 10 && payload[0] == 0x93 && payload.Slice(1, 5).SequenceEqual("NUMPY"u8);

    public static int PayloadOffset(ReadOnlySpan<byte> body)
    {
        if (!IsNpy(body) || body[6] is < 1 or > 3 || body[7] != 0) throw Invalid();
        int start = body[6] == 1 ? 10 : 12;
        if (body.Length < start) throw Invalid();
        int headerLength = start == 10 ? BinaryPrimitives.ReadUInt16LittleEndian(body[8..])
            : BinaryPrimitives.ReadInt32LittleEndian(body[8..]);
        if (headerLength is <= 0 or > ushort.MaxValue) throw Invalid();
        return start + headerLength;
    }

    public static (int Type, int[] Shape) ReadHeader(ReadOnlySpan<byte> body, int maximumRank = 256)
    {
        if (PayloadOffset(body) != body.Length) throw Invalid();
        int start = body[6] == 1 ? 10 : 12;
        var match = Header.Match(Encoding.ASCII.GetString(body[start..]));
        if (!match.Success) throw Invalid();
        int type = match.Groups["type"].Value switch
        {
            "<f4" or "|f4" or "float32" => 1,
            "<u1" or "|u1" => 2,
            "<i1" or "|i1" => 3,
            "<u2" or "|u2" => 4,
            "<i2" or "|i2" => 5,
            "<i4" or "|i4" => 6,
            "<i8" or "|i8" => 7,
            "|b1" or "<b1" => 9,
            "<f2" or "|f2" => 10,
            "<f8" or "|f8" or "float64" => 11,
            "<u4" or "|u4" => 12,
            "<u8" or "|u8" => 13,
            _ => throw Invalid()
        };
        var shapeText = match.Groups["shape"].Value.Trim();
        if (shapeText.EndsWith(',')) shapeText = shapeText[..^1];
        var dimensions = shapeText.Length == 0 ? [] : shapeText.Split(',', StringSplitOptions.TrimEntries);
        if (maximumRank is < 0 or > 256 || dimensions.Length > maximumRank) throw Invalid();
        var shape = new int[dimensions.Length];
        for (int i = 0; i < shape.Length; i++)
            if (!int.TryParse(dimensions[i], NumberStyles.None, CultureInfo.InvariantCulture, out shape[i])) throw Invalid();
        return (type, shape);
    }

    private static InvalidDataException Invalid() =>
        new("Invalid NumPy tensor. Use a little-endian, C-contiguous numeric array.");
}
