using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class OrderStatisticProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side) => new([new(ScalarType.Float32, [side, 4])],
        [new(new OrderStatistic(-1, kind.Kth ? 2 : null, false, kind.IgnoreNaN, kind.OrderIndices, kind.FrequencyMode), [0])],
        [1], 1 << 20);

    internal static (byte[][] Inputs, byte[] Expected) Data(ProbeKind kind, int side, int seed)
    {
        var samples = new float[side * 4];
        var expected = new byte[side * (kind.OrderIndices ? sizeof(long) : sizeof(float))];
        for (int i = 0; i < side; ++i)
        {
            int offset = (seed ^ i) & 3;
            float origin = ((seed % 11 + i) % 17 - 8) * .125f;
            samples[4 * i + offset] = kind.IgnoreNaN ? float.NaN : origin + 4;
            samples[4 * i + ((offset + 1) & 3)] = origin + 2;
            samples[4 * i + ((offset + 2) & 3)] = origin + 1;
            samples[4 * i + ((offset + 3) & 3)] = origin + 7;
            if (kind.FrequencyMode) samples[4 * i + ((offset + 3) & 3)] = origin + 2;
            if (kind.OrderIndices) MemoryMarshal.Cast<byte, long>(expected)[i] =
                kind.FrequencyMode ? Math.Max((offset + 1) & 3, (offset + 3) & 3) : (offset + 1) & 3;
            else MemoryMarshal.Cast<byte, float>(expected)[i] = origin + 2;
        }
        return ([MemoryMarshal.AsBytes(samples.AsSpan()).ToArray()], expected);
    }
}
