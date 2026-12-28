using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class DynamicQuantizationProbe
{
    internal static TensorRegion Build(QuantizedPort output, int side) =>
        new([new(ScalarType.Float32, [side, side])], [new(new DynamicQuantization(output), [0])],
            [1], 16 << 20);

    internal static (byte[][], byte[]) Data(TensorRegion region, int seed)
    {
        var port = ((DynamicQuantization)region.Steps[0].Operation).Output;
        var source = new float[region.Values[0].Bytes / sizeof(float)];
        // Exact binary step, a nonzero offset, and calibrated extrema away from ties.
        float scale = (seed & 1) != 0 ? .25f : .125f;
        const byte zero = 93;
        var encoded = new byte[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            byte value = i == 0 ? (byte)0 : i == 1 ? byte.MaxValue : unchecked((byte)(i * 37 + seed));
            source[i] = (value - zero) * scale;
            encoded[i] = value;
        }
        byte[] expected = port switch
        {
            QuantizedPort.Values => encoded,
            QuantizedPort.Scale => BitConverter.GetBytes(scale),
            _ => [zero]
        };
        return ([MemoryMarshal.AsBytes(source.AsSpan()).ToArray()], expected);
    }
}
