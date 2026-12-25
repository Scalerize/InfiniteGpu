using System.Buffers.Binary;

namespace InfiniteGPU.Compute.Models;

/// <summary>Little-endian fields in the HDF Group file format. An unsigned address must fit a local file offset.</summary>
internal readonly struct Hdf5Fields(ReadOnlyMemory<byte> data)
{
    internal static InvalidDataException Invalid() => new("Invalid or unsupported HDF5 checkpoint structure.");

    internal int Length => data.Length;
    internal ReadOnlySpan<byte> Bytes => data.Span;

    internal Hdf5Fields Slice(int index, int count)
    {
        if (index < 0 || count < 0 || index > data.Length - count) throw Invalid();
        return new(data.Slice(index, count));
    }

    internal int Byte(int index) => Slice(index, 1).Bytes[0];
    internal int UInt16(int index) => BinaryPrimitives.ReadUInt16LittleEndian(Slice(index, 2).Bytes);
    internal uint UInt32(int index) => BinaryPrimitives.ReadUInt32LittleEndian(Slice(index, 4).Bytes);
    internal long Value(int index, int width) => width switch
    {
        2 => UInt16(index),
        4 => UInt32(index),
        8 => BinaryPrimitives.ReadInt64LittleEndian(Slice(index, 8).Bytes) is >= 0 and var n ? n : throw Invalid(),
        _ => throw Invalid()
    };

    internal bool IsUndefined(int index, int width) => !Slice(index, width).Bytes.ContainsAnyExcept(byte.MaxValue);

    internal static int Count(long size) => size is > 0 and <= int.MaxValue ? (int)size : throw Invalid();
}
