using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class QuantileProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side) => new(
        [new(ScalarType.Float32, [side, 4]), new(ScalarType.Float32, [3])],
        [new(new TensorQuantile(-1, false, kind.IgnoreNaN, kind.QuantileMethod), [0, 1])], [2], 1 << 20);

    internal static (byte[][] Inputs, byte[] Expected) Data(ProbeKind kind, int side, int seed)
    {
        float[] offsets = (kind.QuantileMethod, kind.IgnoreNaN) switch
        {
            (QuantileInterpolation.Lower, true) => [0, 2, 2],
            (QuantileInterpolation.Higher, true) => [2, 2, 4],
            (QuantileInterpolation.Nearest, true) => [0, 2, 4],
            (_, true) => [1, 2, 3],
            (QuantileInterpolation.Lower, false) => [0, 2, 4],
            (QuantileInterpolation.Higher, false) => [2, 4, 6],
            (QuantileInterpolation.Nearest, false) => [2, 4, 4],
            (QuantileInterpolation.Midpoint, false) => [1, 3, 5],
            _ => [1.5f, 3, 4.5f]
        };
        var samples = new float[4 * side];
        var expected = new float[3 * side];
        for (int i = 0; i < side; ++i)
        {
            float origin = ((seed % 11 + i) % 17 - 8) * .125f;
            samples[4 * i] = kind.IgnoreNaN ? float.NaN : origin + 6;
            samples[4 * i + 1] = origin;
            samples[4 * i + 2] = origin + 4;
            samples[4 * i + 3] = origin + 2;
            for (int q = 0; q < offsets.Length; ++q) expected[q * side + i] = origin + offsets[q];
        }
        return ([Bytes(samples), Bytes([.25f, .5f, .75f])], Bytes(expected));

        static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    }
}
