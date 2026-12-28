using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Validate numeric NPY metadata and exact payload size without loading Python objects.</summary>
internal static class LocalArray
{
    // Match the entire dictionary. An additional 'descr' field cannot replace
    // a checked numeric type with an object array in a downstream NumPy reader.
    private static readonly Regex Header = new(
        @"\A\{ *'descr' *: *'(?<type>[|<][fiub][1248])' *, *'fortran_order' *: *(?<order>False|True) *, *" +
        @"'shape' *: *\((?<axes>[0-9, ]*)\) *,? *\} *\n\z",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private static string Storage(string dtype) => dtype switch
    {
        "bool" => "|b1", "uint8" or "float8_e4m3fn" or "float8_e5m2" => "|u1", "int8" => "|i1",
        "uint16" or "bfloat16" => "<u2", "uint32" => "<u4", "uint64" => "<u8",
        "int16" => "<i2", "int32" => "<i4", "int64" => "<i8",
        "float16" => "<f2", "float32" => "<f4", "float64" => "<f8",
        _ => throw Invalid()
    };

    internal static int ElementBytes(string dtype) => Storage(dtype)[^1] - '0';

    internal static long[] Read(ReadOnlySpan<byte> data, string dtype, bool output = false)
    {
        if (data.Length < 12 || data[0] != 0x93 || !data[1..6].SequenceEqual("NUMPY"u8) ||
            data[6] is not (1 or 2) || data[7] != 0) throw Invalid();
        int offset = data[6] == 1 ? 10 : 12;
        int length = data[6] == 1 ? BinaryPrimitives.ReadUInt16LittleEndian(data[8..])
            : BinaryPrimitives.ReadInt32LittleEndian(data[8..]);
        if (length is <= 0 or > 10000 || length > data.Length - offset) throw Invalid();
        var match = Header.Match(Encoding.ASCII.GetString(data.Slice(offset, length)));
        if (!match.Success || output && match.Groups["order"].Value != "False") throw Invalid();
        var storage = Storage(dtype);
        if (match.Groups["type"].Value != storage) throw Invalid();
        var axes = match.Groups["axes"].Value.Trim();
        bool comma = axes.EndsWith(',');
        if (comma) axes = axes[..^1];
        string[] fields = axes.Length == 0 ? [] : axes.Split(',', StringSplitOptions.TrimEntries);
        if (fields.Length > 16 || fields.Length == 1 && !comma || fields.Length == 0 && comma) throw Invalid();
        long bytes = storage[^1] - '0';
        var shape = new long[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            if (!int.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out int size) ||
                size > 0 && bytes > int.MaxValue / size) throw Invalid();
            shape[i] = size;
            bytes *= size;
        }
        if (bytes != data.Length - length - offset) throw Invalid();
        return shape;
    }

    private static InvalidDataException Invalid() => new("Expected a complete, fixed-width numeric NPY tensor.");
}
