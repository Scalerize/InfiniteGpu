using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace InfiniteGPU.Compute.Storage;

/// <summary>Canonical little-endian v1 header emitted by workers and region senders.</summary>
public static partial class NumpyHeader
{
    public static byte[] Create(string dtype, int[] shape)
    {
        if (shape.Length > 256 || shape.Any(n => n < 0) || dtype.Length is 0 or > 16 ||
            dtype.Any(c => c is not ('|' or '<') && !char.IsAsciiLetterOrDigit(c)))
            throw new InvalidDataException("Invalid array metadata.");
        var dims = string.Join(", ", shape.Select(i => i.ToString(CultureInfo.InvariantCulture)));
        if (shape.Length == 1) dims += ",";
        var header = $"{{'descr': '{dtype}', 'fortran_order': False, 'shape': ({dims}), }}";
        // NumPy v1 aligns the entire header, including the terminating newline, to 64 bytes.
        int offset = (10 + header.Length + 1 + 63) & ~63;
        var result = GC.AllocateUninitializedArray<byte>(offset);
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
}
