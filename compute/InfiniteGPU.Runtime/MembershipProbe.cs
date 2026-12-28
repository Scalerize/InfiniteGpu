using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class MembershipProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side) =>
        new([new(kind.Type, [side / 2, 2]), new(kind.Type, [side])],
            [new(new SetMembership(kind.Invert), [0, 1])], [2], 1 << 20);

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion region, int side, int seed)
    {
        var op = (SetMembership)region.Steps[0].Operation;
        var spec = region.Values[0];
        byte[][] data = [new byte[spec.Bytes], new byte[spec.Bytes]];
        var result = new byte[side];
        for (int i = 0; i < side; ++i)
        {
            long id = (Math.Abs((long)seed) + i) % side;
            if (spec.Type == ScalarType.Int64)
            {
                // Neighbouring Int64 values collapse if a provider narrows the comparison.
                const long offset = 1L << 55;
                MemoryMarshal.Cast<byte, long>(data[0])[i] = offset + id;
                MemoryMarshal.Cast<byte, long>(data[1])[i] = offset + i / 2 * 2;
            }
            else
            {
                MemoryMarshal.Cast<byte, float>(data[0])[i] = id * .125f;
                MemoryMarshal.Cast<byte, float>(data[1])[i] = (i / 2) * .25f;
            }
            result[i] = (id % 2 == 0) != op.Invert ? (byte)1 : (byte)0;
        }
        if (spec.Type == ScalarType.Float32)
        {
            var x = MemoryMarshal.Cast<byte, float>(data[0]);
            var set = MemoryMarshal.Cast<byte, float>(data[1]);
            // A NaN never matches, while the two signs of zero are equal.
            x[0] = set[0] = float.NaN;
            x[1] = -0f;
            result[0] = op.Invert ? (byte)1 : (byte)0;
            result[1] = op.Invert ? (byte)0 : (byte)1;
        }
        return (data, result);
    }
}
