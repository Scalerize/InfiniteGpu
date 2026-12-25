using static InfiniteGPU.Compute.Models.Hdf5Fields;

namespace InfiniteGPU.Compute.Models;

/// <summary>Object header v1 (HDF5 §IV.A.1.a). Interpret physical layout only. No user attributes,
/// serialized Keras objects, symbolic links, shared messages, filters, drivers or external storage.</summary>
internal sealed class Hdf5Object(int offsets, int lengths)
{
    internal int Messages { get; private set; }
    internal (long Tree, long Heap)? Group { get; private set; }
    internal Queue<(long Start, int Count)> Continuations { get; } = new();
    private string? _type;
    private long[]? _shape;
    private (long Start, long Bytes)? _extent;

    internal void Parse(Hdf5Fields block)
    {
        if ((block.Length & 7) != 0) throw Invalid();
        for (int i = 0; i < block.Length;)
        {
            int type = block.UInt16(i), size = block.UInt16(i + 2);
            if ((size & 7) != 0 || (block.UInt32(i + 4) & ~5u) != 0) throw Invalid();
            var value = block.Slice(i + 8, size);
            i = checked(i + 8 + size);
            Messages++;
            switch (type)
            {
                case 0 or 4 or 5 or 12 or 14 or 18:
                    // Nil, fill value, attribute and modification time messages are inert.
                    break;
                case 1 when _shape == null:
                    _shape = Shape(value);
                    break;
                case 3 when _type == null:
                    _type = DataType(value);
                    break;
                case 8 when _extent == null:
                    if (value.Byte(0) is not (3 or 4) || value.Byte(1) != 1) throw Invalid();
                    _extent = (value.Value(2, offsets), value.Value(2 + offsets, lengths));
                    break;
                case 16:
                    Continuations.Enqueue((value.Value(0, offsets), Count(value.Value(offsets, lengths))));
                    break;
                case 17 when Group == null:
                    Group = (value.Value(0, offsets), value.Value(offsets, offsets));
                    break;
                default:
                    throw Invalid();
            }
        }
        if (Group != null && (_shape != null || _type != null || _extent != null)) throw Invalid();
    }

    internal WeightSlice Weight(string name, string file)
    {
        if (_extent is not { } extent || _type == null || _shape == null ||
            TensorSource.ByteLength(_type, _shape) != extent.Bytes) throw Invalid();
        return new(name, file, extent.Start, extent.Bytes, _type, _shape);
    }

    private long[] Shape(Hdf5Fields data)
    {
        int version = data.Byte(0), rank = data.Byte(1), flags = data.Byte(2);
        if (version is not (1 or 2) || rank > 16 || (flags & ~1) != 0 ||
            version == 2 && data.Byte(3) != (rank == 0 ? 0 : 1)) throw Invalid();
        int start = version == 1 ? 8 : 4;
        if (data.Length < start + lengths * rank * (1 + flags)) throw Invalid();
        var dimensions = new long[rank];
        for (int i = 0; i < rank; i++) dimensions[i] = data.Value(start + lengths * i, lengths);
        return dimensions;
    }

    private static string DataType(Hdf5Fields data)
    {
        int version = data.Byte(0) >> 4, cls = data.Byte(0) & 15, bytes = Count(data.UInt32(4));
        uint flags = data.UInt32(0) >> 8;
        if (version is < 1 or > 4 || data.UInt16(8) != 0 || data.UInt16(10) != 8L * bytes) throw Invalid();
        if (cls == 0 && (flags & ~8u) == 0)
        {
            if (bytes is not (1 or 2 or 4 or 8)) throw Invalid();
            return ((flags & 8) == 0 ? "U" : "I") + (bytes * 8).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // IEEE 754 little-endian, implicit leading bit. Validate the sign, exponent, fraction and bias.
        if (cls != 1 || flags != (uint)((bytes * 8L - 1) * 256 + 32) || data.Byte(14) != 0 ||
            data.Byte(12) != data.Byte(15)) throw Invalid();
        return (bytes, data.Byte(12), data.Byte(13), data.UInt32(16)) switch
        {
            (2, 10, 5, 15) => "F16",
            (2, 7, 8, 127) => "BF16",
            (4, 23, 8, 127) => "F32",
            (8, 52, 11, 1023) => "F64",
            _ => throw Invalid()
        };
    }
}
