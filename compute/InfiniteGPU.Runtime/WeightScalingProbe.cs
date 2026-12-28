using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class WeightScalingProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        bool last = kind.LastChannel;
        var source = new TensorSpec(ScalarType.Float32, last ? [side, 2] : [2, side]);
        var gains = new TensorSpec(ScalarType.Float32, last ? [1, 2] : [2, 1]);
        var op = new WeightScaling(last ? 1 : 0, kind.NormalizationPort, kind.Operation == OperationKind.WeightNormalizationGradient);
        return op.Reverse
            ? new([source, source, gains, gains], [new(op, [0, 1, 2, 3])], [4], 1 << 20)
            : new([source, gains], [new(op, [0, 1])], [2], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (WeightScaling)program.Steps[0].Operation;
        var v = new float[2 * side];
        var dy = new float[v.Length];
        var expected = new float[v.Length];
        float[] gains = [-.25f, .5f];
        float[] stats = [0, 0];
        float[] saved = [1.5f, 2];
        int Index(int channel, int i) => op.Axis == 0 ? channel * side + i : 2 * i + channel;
        for (int c = 0; c < 2; ++c)
        {
            double normSquared = 0, inner = 0;
            for (int i = 0; i < side; ++i)
            {
                int j = Index(c, i);
                v[j] = ((seed + j * 7) % 17 - 8) * .125f;
                dy[j] = ((seed + j * 5) % 13 - 6) * .0625f;
                normSquared += v[j] * v[j];
                inner += v[j] * dy[j];
            }
            double length = op.Reverse ? saved[c] : Math.Sqrt(normSquared);
            stats[c] = (float)(op.Reverse ? inner / length : length);
            for (int i = 0; i < side; ++i)
            {
                int j = Index(c, i);
                double slope = op.Reverse ? dy[j] - v[j] * inner / (length * length) : v[j];
                expected[j] = (float)(gains[c] * slope / length);
            }
        }
        byte[][] inputs = op.Reverse ? [Bytes(dy), Bytes(v), Bytes(gains), Bytes(saved)] : [Bytes(v), Bytes(gains)];
        return (inputs, Bytes(op.Projection == 0 ? expected : stats));

        static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    }
}
