using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services.Inference;

internal static class NumpyTensor
{
    private static readonly Regex Header = new(
        @"'descr'\s*:\s*'(?<type>[^']+)'[^']*'fortran_order'\s*:\s*False[^']*'shape'\s*:\s*\((?<shape>[^)]*)\)",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    public static bool IsNpy(ReadOnlySpan<byte> payload) =>
        payload.Length >= 10 && payload[0] == 0x93 && payload.Slice(1, 5).SequenceEqual("NUMPY"u8);

    public static NamedOnnxValue Decode(string name, ReadOnlySpan<byte> body) => Decode(name, body, null);

    internal static NamedOnnxValue DecodeOwned(string name, byte[] body) => Decode(name, body, body);

    private static NamedOnnxValue Decode(string name, ReadOnlySpan<byte> body, byte[]? owner)
    {
        int offset = PayloadOffset(body);
        if (offset > body.Length) throw Invalid();
        var (type, shape) = ReadHeader(body[..offset]);
        return TensorCodec.FromRaw(name, type, shape, body[offset..], owner);
    }

    internal static int PayloadOffset(ReadOnlySpan<byte> body)
    {
        if (!IsNpy(body) || body[6] is < 1 or > 3 || body[7] != 0) throw Invalid();
        int start = body[6] == 1 ? 10 : 12;
        if (body.Length < start) throw Invalid();
        int headerLength = start == 10 ? BinaryPrimitives.ReadUInt16LittleEndian(body[8..])
            : BinaryPrimitives.ReadInt32LittleEndian(body[8..]);
        if (headerLength is <= 0 or > ushort.MaxValue) throw Invalid();
        return start + headerLength;
    }

    internal static (int Type, int[] Shape) ReadHeader(ReadOnlySpan<byte> body)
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
        if (dimensions.Length > TensorLayout.MaxRank) throw Invalid();
        var shape = new int[dimensions.Length];
        for (int i = 0; i < shape.Length; i++)
            if (!int.TryParse(dimensions[i], NumberStyles.None, CultureInfo.InvariantCulture, out shape[i])) throw Invalid();
        return (type, shape);
    }

    public static async Task<NamedOnnxValue> FromArchiveAsync(string name, byte[] payload, int maxBytes, CancellationToken token)
    {
        using var buffer = new MemoryStream(payload, writable: false);
        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read);
        if (archive.Entries.Count > 1024) throw TensorCodec.Oversize();
        var files = archive.Entries.Where(e => e.FullName.EndsWith(".npy", StringComparison.OrdinalIgnoreCase)).ToArray();
        var selected = files.Length == 1 ? files[0] : files.SingleOrDefault(e => e.FullName == $"{name}.npy");
        if (selected == null || selected.Length < 10 || selected.Length > maxBytes) throw Invalid();
        await using var content = selected.Open();
        var data = GC.AllocateUninitializedArray<byte>((int)selected.Length);
        await content.ReadExactlyAsync(data, token).ConfigureAwait(false);
        if (content.ReadByte() != -1) throw Invalid();
        return DecodeOwned(name, data);
    }

    public static byte[] Encode(object data, int[] shape, int maxBytes)
    {
        if (data is string[] strings)
        {
            int size = Math.Max(1, strings.Length == 0 ? 1 : strings.Max(s => Encoding.UTF8.GetByteCount(s ?? "")));
            if (TensorCodec.Count(shape) != strings.Length) throw Invalid();
            var result = Allocate($"|S{size}", shape, checked(strings.Length * size), maxBytes, out int start);
            var contents = result.AsSpan(start);
            contents.Clear();
            for (int i = 0; i < strings.Length; i++) Encoding.UTF8.GetBytes(strings[i] ?? "", contents.Slice(i * size, size));
            return result;
        }
        var bytes = TensorCodec.Raw(data, out int type);
        return EncodeRaw(bytes, type, shape, maxBytes);
    }

    internal static byte[] EncodeRaw(ReadOnlySpan<byte> bytes, int type, int[] shape, int maxBytes)
    {
        TensorCodec.Validate(type, shape, bytes.Length);
        var dtype = type switch
        {
            1 => "<f4", 2 => "|u1", 3 => "|i1", 4 => "<u2", 5 => "<i2", 6 => "<i4", 7 => "<i8",
            9 => "|b1", 10 => "<f2", 11 => "<f8", 12 => "<u4", 13 => "<u8",
            16 => throw new NotSupportedException("NumPy does not define a standard bfloat16 dtype. Use JSON or IGT."),
            _ => throw Invalid()
        };
        var file = Allocate(dtype, shape, bytes.Length, maxBytes, out int offset);
        bytes.CopyTo(file.AsSpan(offset));
        return file;
    }

    private static byte[] Allocate(string dtype, int[] shape, int length, int maxBytes, out int offset)
    {
        var dims = string.Join(", ", shape.Select(i => i.ToString(CultureInfo.InvariantCulture)));
        if (shape.Length == 1) dims += ",";
        var header = $"{{'descr': '{dtype}', 'fortran_order': False, 'shape': ({dims}), }}";
        // NumPy v1 aligns the entire header, including the terminating newline, to 64 bytes.
        offset = (10 + header.Length + 1 + 63) & ~63;
        if (offset > maxBytes || length > maxBytes - offset) throw TensorCodec.Oversize();
        var result = GC.AllocateUninitializedArray<byte>(offset + length);
        result[0] = 0x93;
        "NUMPY"u8.CopyTo(result.AsSpan(1));
        result[6] = 1;
        result[7] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(8), checked((ushort)(offset - 10)));
        int end = 10 + Encoding.ASCII.GetBytes(header, result.AsSpan(10));
        result.AsSpan(end, offset - 1 - end).Fill((byte)' ');
        result[offset - 1] = (byte)'\n';
        return result;
    }

    private static InvalidDataException Invalid() =>
        new("Invalid NumPy tensor. Use a little-endian, C-contiguous numeric array.");
}
