using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class LayerGradientProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        TensorSpec matrix = new(ScalarType.Float32, [side, side]);
        TensorSpec statistics = new(ScalarType.Float32, [side, 1]);
        TensorSpec affine = new(ScalarType.Float32, [side]);
        if (kind.Operation == OperationKind.RMSNormalizationGradient)
            return new([matrix, matrix, statistics, affine],
                [new(new LayerNormAdjoint(1, kind.NormalizationPort, true), [0, 1, 2, 3])], [4], 1 << 20);
        return new([matrix, matrix, statistics, statistics, affine, affine],
            [new(new LayerNormAdjoint(1, kind.NormalizationPort), [0, 1, 2, 3, 4, 5])], [6], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (LayerNormAdjoint)program.Steps[0].Operation;
        int projection = op.Projection;
        byte[][] data = [.. program.Values.Take(program.InputCount).Select(s => new byte[s.Bytes])];
        var expected = new byte[program.Values[program.InputCount].Bytes];
        var output = MemoryMarshal.Cast<byte, float>(expected);
        Span<float> Values(int slot) => MemoryMarshal.Cast<byte, float>(data[slot]);
        var weights = Values(op.Rms ? 3 : 4);
        var source = Values(1);
        var gradient = Values(0);
        for (int j = 0; j < side; ++j) weights[j] = (j % 5 - 2) * .5f;
        for (int i = 0; i < side; ++i)
        {
            float mean = (i % 3 - 1) * .5f, inverse = i % 2 == 0 ? .25f : .5f;
            if (op.Rms) mean = 0;
            else Values(2)[i] = mean;
            Values(op.Rms ? 2 : 3)[i] = inverse;
            double sum = 0, dot = 0;
            for (int j = 0; j < side; ++j)
            {
                int cell = i * side + j;
                float offset = j % 2 == 0 ? 1 : -1;
                source[cell] = mean + offset;
                float dy = gradient[cell] = (float)(((long)seed + cell) % 7 - 3) * .125f;
                if (!op.Rms) sum += dy * weights[j];
                dot += dy * weights[j] * offset;
                if (projection > 0) output[j] += projection == 1 ? dy * offset * inverse : dy;
            }
            if (projection != 0) continue;
            for (int j = 0; j < side; ++j)
            {
                int cell = i * side + j;
                double scaled = gradient[cell] * weights[j];
                output[cell] = (float)(inverse * (scaled - (sum + dot * (source[cell] - mean) * inverse * inverse) / side));
            }
        }
        return (data, expected);
    }
}
