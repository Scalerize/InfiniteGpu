using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class MaskedSoftmaxProbe
{
    internal static TensorRegion Build(OperationKind kind, int side)
    {
        var op = new MaskedNormalization(kind, 1);
        var logits = new TensorSpec(ScalarType.Float32, [side, side]);
        var mask = new TensorSpec(ScalarType.Bool, [side, side]);
        TensorSpec[] inputs = op.Safe ? [logits] : op.Gradient ? [logits, logits, mask] : [logits, mask];
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion region, int seed)
    {
        var op = (MaskedNormalization)region.Steps[0].Operation;
        int side = (int)region.Values[0].Dimensions[1];
        var data = region.Values.Take(region.InputCount).Select(v => new byte[v.Bytes]).ToArray();
        var expected = new byte[region.Values[0].Bytes];
        var output = MemoryMarshal.Cast<byte, float>(expected);
        var values = MemoryMarshal.Cast<byte, float>(data[0]);
        var probabilities = op.Gradient ? MemoryMarshal.Cast<byte, float>(data[1]) : default;
        for (int row = 0; row < side; ++row)
        {
            float dot = 0;
            for (int j = row * side; j < (row + 1) * side; ++j)
            {
                bool exclude = ((row + j + seed) & 1) != 0;
                float mass = exclude ? 0f : 2f / side;
                if (!op.Safe) data[^1][j] = exclude ? (byte)1 : (byte)0;
                if (op.Gradient)
                {
                    probabilities[j] = mass;
                    values[j] = ((seed + j) % 17 - 8) * .125f;
                    dot += mass * values[j];
                    continue;
                }
                // Include one all-negative-infinity slice in the safe probe.
                // Explicit masks must also suppress arbitrarily large excluded logits.
                if (op.Safe && row == 0) values[j] = float.NegativeInfinity;
                else
                {
                    values[j] = exclude ? (op.Safe ? float.NegativeInfinity : 16f) : .125f * row;
                    output[j] = mass;
                }
            }
            if (op.Gradient)
                for (int j = row * side; j < (row + 1) * side; ++j)
                    output[j] = probabilities[j] * (values[j] - dot);
        }
        return (data, expected);
    }
}
