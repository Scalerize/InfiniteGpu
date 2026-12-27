using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services.Inference;

/// <summary>
/// IGT1 is little-endian. Magic, ONNX type (byte), reserved flags (zero), rank (UInt16),
/// dimensions (Int32 each), then C-contiguous data. No implicit casts or padding.
/// </summary>
internal static class TensorCodec
{
    private static ReadOnlySpan<byte> Magic => "IGT1"u8;

    internal static int HeaderBytes(int rank) => checked(8 + sizeof(int) * rank);

    public static void Verify(ReadOnlySpan<byte> bytes, string? digest)
    {
        if (digest is not { Length: 64 } || !string.Equals(
            Convert.ToHexString(SHA256.HashData(bytes)), digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Tensor SHA-256 verification failed.");
    }

    public static byte[] Encode(object data, int[] shape, int maximumBytes)
    {
        var raw = Raw(data, out int type);
        Validate(type, shape, raw.Length);
        int start = HeaderBytes(shape.Length);
        if (start > maximumBytes || raw.Length > maximumBytes - start) throw Oversize();
        var result = GC.AllocateUninitializedArray<byte>(start + raw.Length);
        WriteHeader(result, type, shape);
        raw.CopyTo(result.AsSpan(start));
        return result;
    }

    internal static void WriteHeader(byte[] result, int type, int[] shape)
    {
        Magic.CopyTo(result);
        result[4] = (byte)type;
        result[5] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(6), (ushort)shape.Length);
        for (int i = 0; i < shape.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8 + i * 4), shape[i]);
    }

    public static NamedOnnxValue Decode(string name, ReadOnlySpan<byte> body) => Decode(name, body, null);

    // Take ownership only of a freshly downloaded and verified buffer. A view keeps
    // the underlying bytes alive for NativeOnnxValue even after the async call returns.
    internal static NamedOnnxValue DecodeOwned(string name, byte[] body) => Decode(name, body, body);

    private static NamedOnnxValue Decode(string name, ReadOnlySpan<byte> body, byte[]? owner)
    {
        if (body.Length < 8 || !body.StartsWith(Magic) || body[5] != 0)
            throw new InvalidDataException("Unsupported or incomplete IGT header.");
        int type = body[4];
        int rank = BinaryPrimitives.ReadUInt16LittleEndian(body[6..]);
        if (rank > TensorLayout.MaxRank || body.Length < HeaderBytes(rank)) throw Oversize();
        var shape = new int[rank];
        for (int i = 0; i < rank; i++) shape[i] = BinaryPrimitives.ReadInt32LittleEndian(body[(8 + i * 4)..]);
        return FromRaw(name, type, shape, body[HeaderBytes(rank)..], owner);
    }

    public static NamedOnnxValue FromRaw(string name, int type, int[] shape, ReadOnlySpan<byte> raw, byte[]? owner = null)
    {
        Validate(type, shape, raw.Length);
        return type switch
        {
            1 => Tensor<float>(name, raw, shape, owner),
            2 => Tensor<byte>(name, raw, shape, owner),
            3 => Tensor<sbyte>(name, raw, shape, owner),
            4 => Tensor<ushort>(name, raw, shape, owner),
            5 => Tensor<short>(name, raw, shape, owner),
            6 => Tensor<int>(name, raw, shape, owner),
            7 => Tensor<long>(name, raw, shape, owner),
            9 when !raw.ContainsAnyExcept((byte)0, (byte)1) => Tensor<bool>(name, raw, shape, owner),
            10 => Tensor<Float16>(name, raw, shape, owner),
            11 => Tensor<double>(name, raw, shape, owner),
            12 => Tensor<uint>(name, raw, shape, owner),
            13 => Tensor<ulong>(name, raw, shape, owner),
            16 => Tensor<BFloat16>(name, raw, shape, owner),
            _ => throw new InvalidDataException("Unsupported tensor type or invalid boolean payload.")
        };
    }

    private static NamedOnnxValue Tensor<T>(string name, ReadOnlySpan<byte> raw, int[] shape, byte[]? owner) where T : unmanaged
    {
        int start = owner is null ? 0 : owner.Length - raw.Length;
        Memory<T> data = owner is not null && raw.Length > 0 && start % Unsafe.SizeOf<T>() == 0
            ? new PayloadMemory<T>(owner, start).Memory
            : MemoryMarshal.Cast<byte, T>(raw).ToArray();
        return NamedOnnxValue.CreateFromTensor(name, new DenseTensor<T>(data, shape));
    }

    private sealed class PayloadMemory<T>(byte[] bytes, int start) : MemoryManager<T> where T : unmanaged
    {
        public override Span<T> GetSpan() => MemoryMarshal.Cast<byte, T>(bytes.AsSpan(start));
        public override MemoryHandle Pin(int elementIndex = 0)
        {
            if ((uint)elementIndex > (uint)GetSpan().Length) throw new ArgumentOutOfRangeException(nameof(elementIndex));
            return bytes.AsMemory(start + elementIndex * Unsafe.SizeOf<T>()).Pin();
        }
        // The returned handle directly owns its pinned byte[] GCHandle.
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    public static ReadOnlySpan<byte> Raw(object data, out int type)
    {
        switch (data)
        {
            case float[] a: type = 1; return MemoryMarshal.AsBytes(a.AsSpan());
            // CLR primitive-array casts can succeed across signed/unsigned pairs.
            // Test the exact runtime type for the first member of each pair.
            case byte[] a when data.GetType() == typeof(byte[]): type = 2; return a;
            case sbyte[] a: type = 3; return MemoryMarshal.AsBytes(a.AsSpan());
            case ushort[] a when data.GetType() == typeof(ushort[]): type = 4; return MemoryMarshal.AsBytes(a.AsSpan());
            case short[] a: type = 5; return MemoryMarshal.AsBytes(a.AsSpan());
            case int[] a when data.GetType() == typeof(int[]): type = 6; return MemoryMarshal.AsBytes(a.AsSpan());
            case long[] a when data.GetType() == typeof(long[]): type = 7; return MemoryMarshal.AsBytes(a.AsSpan());
            case bool[] a: type = 9; return MemoryMarshal.AsBytes(a.AsSpan());
            case Float16[] a: type = 10; return MemoryMarshal.AsBytes(a.AsSpan());
            case double[] a: type = 11; return MemoryMarshal.AsBytes(a.AsSpan());
            case uint[] a: type = 12; return MemoryMarshal.AsBytes(a.AsSpan());
            case ulong[] a: type = 13; return MemoryMarshal.AsBytes(a.AsSpan());
            case BFloat16[] a: type = 16; return MemoryMarshal.AsBytes(a.AsSpan());
            default: throw new NotSupportedException("A fixed-width ONNX tensor is required.");
        }
    }

    public static int Count(int[] shape)
    {
        if (shape.Length > TensorLayout.MaxRank) throw Oversize();
        int product = 1;
        bool empty = false;
        foreach (int d in shape)
        {
            if (d < 0 || (d > 0 && product > Array.MaxLength / d)) throw Oversize();
            if (d == 0) empty = true;
            else product *= d;
        }
        return empty ? 0 : product;
    }

    public static void Validate(int type, int[] shape, int length)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("The binary tensor format is little-endian.");
        if (type is not (>= 1 and <= 7 or >= 9 and <= 13 or 16) || TensorLayout.Bytes(type, Count(shape)) != length)
            throw new InvalidDataException("Tensor shape, element type and byte length do not match.");
    }

    internal static InvalidDataException Oversize() => new("Invalid tensor shape or configured tensor limit exceeded.");
}
