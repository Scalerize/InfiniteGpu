using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class GroupGradientProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var data = new TensorSpec(ScalarType.Float32, [2, 4, side]);
        var stats = new TensorSpec(ScalarType.Float32, [2, 2]);
        var op = new GroupNormAdjoint(2, kind.NormalizationPort);
        return new([data, data, stats, stats, new(ScalarType.Float32, [4])],
            [new(op, [0, 1, 2, 3, 4])], [5], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (GroupNormAdjoint)program.Steps[0].Operation;
        var dy = new float[8 * side];
        var x = new float[dy.Length];
        float[] mean = [.25f, -.125f, .125f, -.25f], inverse = [.5f, 1, 1, .5f];
        float[] weight = [1, -.5f, .25f, 2];
        var dx = new float[dy.Length];
        var dw = new float[4];
        var db = new float[4];
        for (int row = 0; row < 4; ++row)
        {
            int start = row * 2 * side;
            double sum = 0, dot = 0;
            for (int i = start; i < start + 2 * side; ++i)
            {
                int channel = i / side % 4;
                dy[i] = ((seed + i * 7) % 17 - 8) * .125f;
                x[i] = ((seed + i * 3) % 13 - 6) * .25f;
                float normalized = (x[i] - mean[row]) * inverse[row];
                sum += dy[i] * weight[channel];
                dot += dy[i] * weight[channel] * normalized;
                dw[channel] += dy[i] * normalized;
                db[channel] += dy[i];
            }
            for (int i = start; i < start + 2 * side; ++i)
            {
                float normalized = (x[i] - mean[row]) * inverse[row];
                dx[i] = (float)((dy[i] * weight[i / side % 4] - (sum + dot * normalized) / (2 * side)) * inverse[row]);
            }
        }
        return ([Bytes(dy), Bytes(x), Bytes(mean), Bytes(inverse), Bytes(weight)],
            Bytes(op.Projection switch { 0 => dx, 1 => dw, _ => db }));

        static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    }
}
