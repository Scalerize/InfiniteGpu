using System;
using InfiniteGPU.Compute.Storage;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

internal static class NumpyTensor
{
    public static bool IsNpy(ReadOnlySpan<byte> payload) => NumpyHeader.IsNpy(payload);

    public static NamedOnnxValue Decode(string name, ReadOnlySpan<byte> body) => Decode(name, body, null);

    internal static NamedOnnxValue DecodeOwned(string name, byte[] body) => Decode(name, body, body);

    private static NamedOnnxValue Decode(string name, ReadOnlySpan<byte> body, byte[]? owner)
    {
        int offset = PayloadOffset(body);
        if (offset > body.Length) throw Invalid();
        var (type, shape) = ReadHeader(body[..offset]);
        return TensorCodec.FromRaw(name, type, shape, body[offset..], owner);
    }

    internal static int PayloadOffset(ReadOnlySpan<byte> body) => NumpyHeader.PayloadOffset(body);

    internal static (int Type, int[] Shape) ReadHeader(ReadOnlySpan<byte> body) =>
        NumpyHeader.ReadHeader(body, TensorLayout.MaxRank);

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
        byte[] header = NumpyHeader.Create(dtype, shape);
        offset = header.Length;
        if (offset > maxBytes || length > maxBytes - offset) throw TensorCodec.Oversize();
        var result = GC.AllocateUninitializedArray<byte>(offset + length);
        header.CopyTo(result, 0);
        return result;
    }

    private static InvalidDataException Invalid() =>
        new("Invalid NumPy tensor. Use a little-endian, C-contiguous numeric array.");
}
