using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class PrefixProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var op = new CumulativeExtremum(1, kind.MinimumPrefix, kind.Output == ScalarType.Int64);
        return new([new(ScalarType.Float32, [2, side])], [new(op, [0])], [1], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (CumulativeExtremum)program.Steps[0].Operation;
        var samples = new float[2 * side];
        var values = new float[samples.Length];
        var indices = new long[samples.Length];
        for (int row = 0; row < 2; ++row)
        {
            int best = 0, offset = row * side;
            for (int j = 0; j < side; ++j)
            {
                int i = offset + j;
                float sample = j <= 1 ? 0 : (int)((uint)(seed + i * 7) % 17) * .125f - 1;
                samples[i] = sample;
                if (op.Minimum ? sample <= samples[offset + best] : sample >= samples[offset + best]) best = j;
                values[i] = samples[offset + best];
                indices[i] = best;
            }
        }
        byte[] expected = op.Indices ? MemoryMarshal.AsBytes(indices.AsSpan()).ToArray()
            : MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        return ([MemoryMarshal.AsBytes(samples.AsSpan()).ToArray()], expected);
    }
}
