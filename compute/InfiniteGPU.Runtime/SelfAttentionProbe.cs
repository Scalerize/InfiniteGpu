using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Two independent heads with distinct biases and a reversed output projection.</summary>
internal static class SelfAttentionProbe
{
    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        int length = Math.Min(32, side);
        var op = new ProjectedSelfAttention(4, 2, kind.AverageHeads);
        if (kind.ReturnWeights) op = op.Weights();
        return new([Fp(1, length, 4), Fp(12, 4), Fp(12), Fp(4, 4), Fp(4)],
            [new(op, [0, 0, 0, 1, 2, 3, 4])], [5], 1 << 20);

        static TensorSpec Fp(params long[] shape) => new(ScalarType.Float32, shape);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        int length = (int)program.Values[0].Dimensions[1];
        var op = (ProjectedSelfAttention)program.Steps[0].Operation;
        var x = new float[length * 4];
        var inWeight = new float[48];
        var outWeight = new float[16];
        var inBias = new float[12];
        float[] outBias = [-.25f, .5f, .25f, -.125f];
        for (int i = 0; i < x.Length; ++i) x[i] = (float)(((long)i * 5 + seed) % 17 - 8) * .125f;
        for (int i = 0; i < 12; ++i)
        {
            inWeight[i * 4 + i % 4] = 1;
            inBias[i] = (i - 5) * .125f;
        }
        for (int i = 0; i < 4; ++i) outWeight[i * 4 + 3 - i] = 1;
        var result = new float[program.Values[5].Bytes / sizeof(float)];
        var row = new double[length];
        for (int h = 0; h < 2; ++h)
        for (int i = 0; i < length; ++i)
        {
            double total = 0;
            for (int j = 0; j < length; ++j)
            {
                double dot = 0;
                for (int c = 2 * h; c < 2 * h + 2; ++c)
                    dot += (x[i * 4 + c] + inBias[c]) * (x[j * 4 + c] + inBias[4 + c]);
                row[j] = Math.Exp(dot / Math.Sqrt(2));
                total += row[j];
            }
            if (op.ReturnWeights)
            {
                int start = (op.AverageWeights ? i : h * length + i) * length;
                for (int j = 0; j < length; ++j)
                    result[start + j] += (float)(row[j] / total * (op.AverageWeights ? .5 : 1));
                continue;
            }
            for (int c = 2 * h; c < 2 * h + 2; ++c)
            {
                double context = 0;
                for (int j = 0; j < length; ++j)
                    context += row[j] * (x[j * 4 + c] + inBias[8 + c]);
                result[i * 4 + 3 - c] = (float)(context / total + outBias[3 - c]);
            }
        }
        return ([Bytes(x), Bytes(inWeight), Bytes(inBias), Bytes(outWeight), Bytes(outBias)], Bytes(result));

        static byte[] Bytes(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    }
}
