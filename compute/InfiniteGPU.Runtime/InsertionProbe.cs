using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class InsertionProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side) =>
        new([new(kind.Type, [2, side]), new(kind.Type, [2, side + 1])],
            [new(new SortedInsertion(kind.UpperBound), [0, 1])], [2], 1 << 20);

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        int width = (int)program.Values[0].Dimensions[^1];
        bool right = ((SortedInsertion)program.Steps[0].Operation).Right;
        bool wide = program.Values[0].Type == ScalarType.Int64;
        byte[][] data = [new byte[program.Values[0].Bytes], new byte[program.Values[1].Bytes]];
        long[] expected = new long[2 * (width + 1)];
        for (int row = 0; row < 2; ++row)
        {
            long offset = wide ? (1L << 55) * (1 - 2 * row) : -row * width;
            for (int i = 0; i < width; ++i)
                Write(data[0], row * width + i, offset + i / 2);
            for (int i = 0; i <= width; ++i)
            {
                int slot = row * (width + 1) + i;
                long query = (Math.Abs((long)seed) + i) % (width / 2 + 2) - 1;
                Write(data[1], slot, offset + query);
                expected[slot] = Math.Clamp(2 * (query + (right ? 1 : 0)), 0, width);
            }
        }
        if (!wide)
        {
            MemoryMarshal.Cast<byte, float>(data[1])[0] = float.NaN;
            expected[0] = width;
        }
        return (data, MemoryMarshal.AsBytes(expected.AsSpan()).ToArray());

        void Write(byte[] buffer, int index, long value)
        {
            if (wide) MemoryMarshal.Cast<byte, long>(buffer)[index] = value;
            else MemoryMarshal.Cast<byte, float>(buffer)[index] = .25f * value;
        }
    }
}
