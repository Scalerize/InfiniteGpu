using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Compute.Models;

/// <summary>Writes a single contiguous, detached CPU tensor, compatible with the
/// weights-only loader and the TorchScript IValue reader. No caller-supplied opcodes,
/// object names, classes, paths or executable objects enter the metadata.</summary>
internal static class TorchTensorArchive
{
    internal static byte[] Write(ScalarType type, ReadOnlySpan<long> dimensions, ReadOnlySpan<byte> data,
        int capacity, CancellationToken token)
    {
        if (!BitConverter.IsLittleEndian || dimensions.Length > 8 || data.IsEmpty || data.Length > capacity)
            throw Invalid();
        var (storage, width) = type switch
        {
            ScalarType.Float32 => ("FloatStorage", 4),
            ScalarType.Float64 => ("DoubleStorage", 8),
            ScalarType.Float16 => ("HalfStorage", 2),
            ScalarType.BFloat16 => ("BFloat16Storage", 2),
            ScalarType.Complex64 => ("ComplexFloatStorage", 8),
            ScalarType.Int64 => ("LongStorage", 8),
            ScalarType.Int32 => ("IntStorage", 4),
            ScalarType.Int16 => ("ShortStorage", 2),
            ScalarType.Int8 => ("CharStorage", 1),
            ScalarType.UInt8 => ("ByteStorage", 1),
            ScalarType.Bool => ("BoolStorage", 1),
            _ => throw Invalid()
        };
        Span<long> strides = stackalloc long[dimensions.Length];
        int count = 1;
        for (int i = dimensions.Length - 1; i >= 0; --i)
        {
            if (dimensions[i] <= 0 || dimensions[i] > data.Length / width / count) throw Invalid();
            strides[i] = count;
            count *= (int)dimensions[i];
        }
        if (count * width != data.Length ||
            type == ScalarType.Bool && data.ContainsAnyExcept((byte)0, (byte)1)) throw Invalid();
        token.ThrowIfCancellationRequested();

        using var metadata = new MemoryStream(384);
        metadata.Write([0x80, 2]);
        metadata.Write("ctorch._utils\n_rebuild_tensor_v2\n(("u8);
        Text("storage"u8);
        metadata.Write("ctorch\n"u8);
        metadata.Write(Encoding.ASCII.GetBytes(storage));
        metadata.WriteByte(10);
        Text("0"u8);
        Text("cpu"u8);
        Integer(count);
        metadata.Write("tQ"u8);
        Integer(0);
        Tuple(dimensions);
        Tuple(strides);
        metadata.WriteByte(0x89);
        metadata.Write("ccollections\nOrderedDict\n)RtR."u8);
        using var result = new MemoryStream(checked(data.Length + 1024));
        using (var zip = new ZipArchive(result, ZipArchiveMode.Create, leaveOpen: true))
        {
            Entry(zip, "archive/data.pkl", metadata.GetBuffer().AsSpan(0, (int)metadata.Length), token);
            Entry(zip, "archive/data/0", data, token);
            Entry(zip, "archive/byteorder", "little"u8, token);
            Entry(zip, "archive/version", "3\n"u8, token);
        }
        if (result.Length > capacity) throw Invalid();
        return result.ToArray();

        void Tuple(ReadOnlySpan<long> fields)
        {
            metadata.WriteByte((byte)'(');
            foreach (long value in fields) Integer((int)value);
            metadata.WriteByte((byte)'t');
        }

        void Integer(int value)
        {
            metadata.WriteByte((byte)'J');
            WriteInt(value);
        }

        void Text(ReadOnlySpan<byte> utf8)
        {
            metadata.WriteByte((byte)'X');
            WriteInt(utf8.Length);
            metadata.Write(utf8);
        }

        void WriteInt(int number)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, number);
            metadata.Write(bytes);
        }
    }

    private static void Entry(ZipArchive zip, string name, ReadOnlySpan<byte> content, CancellationToken token)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
        entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var destination = entry.Open();
        while (!content.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int take = Math.Min(65536, content.Length);
            destination.Write(content[..take]);
            content = content[take..];
        }
    }

    private static InvalidDataException Invalid() => new("Unsupported tensor or insufficient checkpoint capacity.");
}
