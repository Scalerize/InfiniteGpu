using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class HistogramProbe
{
    internal static (byte[][] Inputs, byte[] Expected) Covariance(OperationKind kind, int side, int seed)
    {
        int samples = checked(side * 3);
        var values = new float[2 * samples];
        for (int i = 0; i < samples; i++)
        {
            float value = i % 3 - 1;
            values[i] = value + seed % 8;
            values[i + samples] = -2 * value;
        }
        float variance = 2f * side / (samples - 1);
        float[] result = kind == OperationKind.Correlation ? [1, -1, -1, 1]
            : [variance, -2 * variance, -2 * variance, 4 * variance];
        return ([MemoryMarshal.AsBytes(values.AsSpan()).ToArray()], MemoryMarshal.AsBytes(result.AsSpan()).ToArray());
    }

    internal static TensorRegion Build(OperationKind kind, int side)
    {
        bool integer = kind == OperationKind.BinCount;
        var operation = integer ? new Histogram(HistogramMethod.Counts, [4])
            : new Histogram(HistogramMethod.Legacy, [4], maximum: 8);
        var input = new TensorSpec(integer ? ScalarType.Int64 : ScalarType.Float32, [8 * side]);
        return new([input], [new(operation, [0])], [1], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var input = program.Values[0];
        var bytes = new byte[input.Bytes];
        var output = new byte[program.Values[^1].Bytes];
        int n = (int)input.Dimensions[0];
        if (input.Type == ScalarType.Int64)
        {
            var data = MemoryMarshal.Cast<byte, long>(bytes);
            for (int i = 0; i < n; ++i) data[i] = (i + seed) & 3;
            MemoryMarshal.Cast<byte, long>(output).Fill(n / 4);
        }
        else
        {
            var data = MemoryMarshal.Cast<byte, float>(bytes);
            for (int i = 0; i < n; ++i) data[i] = ((i + seed) & 7) + .25f;
            MemoryMarshal.Cast<byte, float>(output).Fill(n / 4);
        }
        return ([bytes], output);
    }
}
