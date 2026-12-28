using System.Buffers.Binary;
using System.Text;

namespace InfiniteGPU.Compute.Models;

/// <summary>A forward-only reader for the map, string and ndarray records used by Flax state dictionaries.
/// Model data is skipped by position. The optional recording contains only bytes consumed as metadata.</summary>
internal sealed class FlaxMessagePack(long size, int limit, CheckpointRanges.ReadRange read, int readAhead,
    Stream? recording, CancellationToken cancellation)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly CheckpointRanges _ranges = new(size, limit, read, readAhead, recording, cancellation);
    internal long Position { get; private set; }
    internal int MetadataBytes => _ranges.MetadataBytes;

    internal static InvalidDataException Invalid() => new("Invalid Flax MessagePack checkpoint.");

    internal async ValueTask<byte> TokenAsync() => (await ReadAsync(1)).Span[0];

    internal async ValueTask<int> MapAsync(byte token)
    {
        long count = token switch
        {
            >= 0x80 and < 0x90 => token & 15,
            0xde => await IntegerAsync(2),
            0xdf => await IntegerAsync(4),
            _ => throw Invalid()
        };
        // At least one key byte and one value byte must remain per entry.
        if (count > (limit - MetadataBytes) / 2 || count > (size - Position) / 2) throw Invalid();
        return (int)count;
    }

    internal async ValueTask<long> DimensionAsync(byte token) => token switch
    {
        < 0x80 => token,
        0xcc => await IntegerAsync(1),
        0xcd => await IntegerAsync(2),
        0xce => await IntegerAsync(4),
        0xcf => await IntegerAsync(8),
        _ => throw Invalid()
    };

    internal async ValueTask<string> KeyAsync()
    {
        byte token = await TokenAsync();
        if (token < 0x80 || token is >= 0xcc and <= 0xcf)
            return (await DimensionAsync(token)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        long length = token switch
        {
            >= 0xa0 and < 0xc0 => token & 31,
            0xd9 or 0xc4 => await IntegerAsync(1),
            0xda or 0xc5 => await IntegerAsync(2),
            0xdb or 0xc6 => await IntegerAsync(4),
            _ => throw Invalid()
        };
        if (length < 1 || length > limit - MetadataBytes) throw Invalid();
        return Utf8.GetString((await ReadAsync((int)length)).Span);
    }

    internal async ValueTask<WeightSlice> ArrayAsync(byte token, string file, string name)
    {
        long length = token switch
        {
            0xc7 => await IntegerAsync(1),
            0xc8 => await IntegerAsync(2),
            0xc9 => await IntegerAsync(4),
            >= 0xd4 and <= 0xd8 => 1L << (token - 0xd4),
            _ => throw Invalid()
        };
        int type = await TokenAsync();
        if (length < 1 || length > size - Position || type is not (1 or 3)) throw Invalid();
        long end = Position + length;
        if (await ArrayLengthAsync() != 3) throw Invalid();
        long rank = await ArrayLengthAsync();
        // Keep the worker's existing SafeTensors shape contract.
        if (rank > 16 || type == 3 && rank != 0) throw Invalid();
        long[] dimensions = new long[rank];
        for (int i = 0; i < dimensions.Length; i++)
            dimensions[i] = await DimensionAsync(await TokenAsync());
        string dtype = DType(await KeyAsync());
        long payload = (await TokenAsync()) switch
        {
            0xc4 => await IntegerAsync(1),
            0xc5 => await IntegerAsync(2),
            0xc6 => await IntegerAsync(4),
            _ => throw Invalid()
        };
        if (payload != end - Position || payload != TensorSource.ByteLength(dtype, dimensions)) throw Invalid();
        var result = new WeightSlice(name, file, Position, payload, dtype, dimensions);
        Position = end;
        return result;
    }

    private async ValueTask<long> ArrayLengthAsync()
    {
        byte tag = await TokenAsync();
        return tag switch
        {
            >= 0x90 and < 0xa0 => tag & 15,
            0xdc => await IntegerAsync(2),
            0xdd => await IntegerAsync(4),
            _ => throw Invalid()
        };
    }

    private static string DType(string name) => name switch
    {
        "float32" => "F32", "float16" => "F16", "bfloat16" => "BF16", "float64" => "F64",
        "int32" => "I32", "int16" => "I16", "int8" => "I8", "int64" => "I64",
        "uint32" => "U32", "uint16" => "U16", "uint8" => "U8", "uint64" => "U64",
        "bool" => "BOOL",
        _ => throw new NotSupportedException("Unsupported Flax tensor storage type.")
    };

    private async ValueTask<long> IntegerAsync(int width)
    {
        var bytes = await ReadAsync(width);
        return width switch
        {
            1 => bytes.Span[0],
            2 => BinaryPrimitives.ReadUInt16BigEndian(bytes.Span),
            4 => BinaryPrimitives.ReadUInt32BigEndian(bytes.Span),
            8 => BinaryPrimitives.ReadInt64BigEndian(bytes.Span) is >= 0 and var value ? value : throw Invalid(),
            _ => throw Invalid()
        };
    }

    private async ValueTask<ReadOnlyMemory<byte>> ReadAsync(int count)
    {
        var result = await _ranges.ReadAsync(Position, count);
        Position += count;
        return result;
    }
}
