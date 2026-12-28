using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class ComponentProbe
{
    internal static TensorRegion Build(ProbeKind key, int side)
    {
        if (key.Operation == OperationKind.Frexp)
            return new([new(ScalarType.Float32, [side, 7])],
                [new(new FloatDecomposition(key.ExponentComponent), [0])], [1], 1 << 20);
        TensorSpec counts = new(ScalarType.Int64, [side]);
        return key.Type == ScalarType.Int64
            ? new([counts], [new(new TensorRepeats(side, true), [0])], [1], 1 << 20)
            : new([new(ScalarType.Float32, [side, 2]), counts],
                [new(new TensorRepeats(side, false, 0), [0,1])], [2], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var output = new byte[program.Values[^1].Bytes];
        int n = (int)program.Values[0].Dimensions[0];
        if (program.Steps[0].Operation is FloatDecomposition component)
        {
            ReadOnlySpan<float> values = [-.125f, -0f, .5f, -16f, 35, .875f, 0f];
            ReadOnlySpan<float> mantissas = [-.5f, -0f, .5f, -.5f, 35f / 64f, .875f, 0f];
            ReadOnlySpan<int> exponents = [-2, 0, 0, 5, 6, 0, 0];
            float[] x = new float[n * 7];
            for (int i = 0; i < x.Length; ++i)
            {
                int k = (int)((uint)(i + seed) % 7);
                x[i] = values[k];
                if (component.Exponent) MemoryMarshal.Cast<byte, int>(output)[i] = exponents[k];
                else MemoryMarshal.Cast<byte, float>(output)[i] = mantissas[k];
            }
            return ([MemoryMarshal.AsBytes(x.AsSpan()).ToArray()], output);
        }

        long[] counts = new long[n];
        float[] source = new float[n * 2];
        for (int i = 0, j = 0; i < n; ++i)
        {
            int length = i == n - 1 && (n & 1) != 0 ? 1 : (i + seed & 1) * 2;
            counts[i] = length;
            float a = source[2 * i] = i + .5f;
            float b = source[2 * i + 1] = -i - 1;
            for (int k = 0; k < length; ++k, ++j)
            {
                if (program.InputCount == 1) MemoryMarshal.Cast<byte, long>(output)[j] = i;
                else
                {
                    MemoryMarshal.Cast<byte, float>(output)[2 * j] = a;
                    MemoryMarshal.Cast<byte, float>(output)[2 * j + 1] = b;
                }
            }
        }
        byte[] lengths = MemoryMarshal.AsBytes(counts.AsSpan()).ToArray();
        return program.InputCount == 1 ? ([lengths], output) :
            ([MemoryMarshal.AsBytes(source.AsSpan()).ToArray(), lengths], output);
    }
}
