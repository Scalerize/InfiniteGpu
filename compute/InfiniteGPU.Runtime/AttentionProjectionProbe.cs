using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class AttentionProjectionProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        // Vary token count and head width without ever exceeding the probe budget.
        int width = Math.Min(64, side);
        TensorSpec packed = new(ScalarType.Float32, [1, side, 3 * width]);
        TensorSpec bias = new(ScalarType.Float32, [3 * width]);
        return new([packed, bias], [new(new PackedAttentionProjection(2, kind.QkvPort), [0, 1])], [2], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var op = (PackedAttentionProjection)program.Steps[0].Operation;
        var shape = program.Values[2].Dimensions;
        int tokens = (int)shape[2], channels = (int)shape[3], width = channels * op.Heads;
        var packed = new float[tokens * 3 * width];
        var bias = new float[3 * width];
        var result = new float[tokens * width];
        for (int i = 0; i < packed.Length; ++i) packed[i] = (float)(((long)i * 37 + seed) % 29 - 14) * .125f;
        for (int i = 0; i < bias.Length; ++i) bias[i] = (i % 7 - 3) * .25f;
        for (int t = 0; t < tokens; ++t)
        for (int h = 0; h < op.Heads; ++h)
        for (int d = 0; d < channels; ++d)
        {
            int c = op.Projection * width + h * channels + d;
            double sum = packed[t * 3 * width + c] + bias[c];
            result[(h * tokens + t) * channels + d] = (float)(op.Projection == 0 ? sum / Math.Sqrt(channels) : sum);
        }
        return ([Bytes(packed), Bytes(bias)], Bytes(result));

        static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    }
}
