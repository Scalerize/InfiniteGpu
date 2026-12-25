using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class HalfPrecisionRowTests
{
    [Theory]
    [InlineData("F16")]
    [InlineData("BF16")]
    public void EveryBitPatternMatchesTheScalarCastIncludingNaNs(string precision)
    {
        const int rows = 257;
        const int columns = 269;
        const int length = rows * columns;
        const int guard = 5;
        const int offset = 7;
        var storage = Enumerable.Repeat(42f, length + 2 * guard).ToArray();
        var output = storage.AsSpan(guard, length);

        // A nonaligned file offset, one unrequested row and an incomplete SIMD tail.
        var bytes = new byte[offset + (rows + 1) * columns * sizeof(ushort)];
        var input = MemoryMarshal.Cast<byte, ushort>(bytes.AsSpan(offset + columns * sizeof(ushort)));
        var reference = new uint[length];
        for (int i = 0; i < length; ++i)
        {
            ushort word = unchecked((ushort)(i * 17093 + 13));
            input[i] = word;
            reference[i] = precision == "BF16" ? (uint)word << 16 :
                BitConverter.SingleToUInt32Bits((float)BitConverter.UInt16BitsToHalf(word));
        }
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, bytes);
            using var source = new DenseMatrixRows(new("a", path, offset, bytes.Length - offset, precision, [rows + 1, columns]));
            source.ReadRows(1, rows, output, default);
        }
        finally { File.Delete(path); }

        Assert.Equal(reference, MemoryMarshal.Cast<float, uint>(output).ToArray());
        Assert.All(storage[..guard], value => Assert.Equal(42f, value));
        Assert.All(storage[^guard..], value => Assert.Equal(42f, value));
    }
}
