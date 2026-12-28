using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class AttentionResultProbe
{
    internal static IEnumerable<AttentionResult> Cases()
    {
        foreach (var layer in new[] { new Attention(), new Attention(causal: true), new Attention(masked: true) })
        foreach (var layout in Enum.GetValues<AttentionResultLayoutKind>())
        foreach (bool backward in new[] { false, true })
        for (int port = 0; port < (backward ? layer.Masked ? 4 : 3 : 2); port++)
            yield return new(layer, port, backward, layout);
    }

    internal static TensorRegion Build(AttentionResult op, int side)
    {
        const ScalarType type = ScalarType.Float32;
        var item = new TensorSpec(type, op.SequenceMajor ? [1, side, 1, 4] : [1, 1, side, 4]);
        var rows = new TensorSpec(type, op.Column ? [1, 1, side, 1] : [1, 1, side]);
        List<TensorSpec> inputs = op.Backward ? [item, item, item, item, item, rows] : [item, item, item];
        if (op.Layer.Masked) inputs.Add(new(type, op.Projection == 3 ? [1, 1, side, side] : [side, side]));
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Count)])], [inputs.Count], 1 << 20);
    }

    // Independent scalar reference, small dot products accumulated in double.
    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var op = (AttentionResult)program.Steps[0].Operation;
        int n = (int)program.Values[0].Dimensions[op.SequenceMajor ? 1 : 2];
        float[] q = Samples(3), k = Samples(5), v = Samples(11), dy = Samples(7);
        float[] output = new float[q.Length], saved = new float[n];
        float[] dq = new float[q.Length], dk = new float[k.Length], dv = new float[v.Length];
        float[] mask = op.Layer.Masked ? new float[n * n] : [];
        float[] biasGradient = op.Projection == 3 ? new float[n * n] : [];
        double[] scores = new double[n];
        double scale = op.Layer.Scale ?? .5f;
        for (int row = 0; row < n; ++row)
        {
            double total = 0;
            for (int col = 0; col < n; ++col)
            {
                double product = 0;
                for (int d = 0; d < 4; ++d)
                    product += q[4 * row + d] * k[4 * col + d];
                double bias = op.Layer.Masked ? mask[n * row + col] = (row + col) % 3 * -.5f : 0;
                if (op.Layer.Causal && col > row) bias = double.NegativeInfinity;
                total += scores[col] = Math.Exp(product * scale + bias);
            }
            saved[row] = (float)Math.Log(total);
            double center = 0;
            for (int col = 0; col < n; ++col)
            for (int d = 0; d < 4; ++d)
            {
                double weight = scores[col] / total;
                int a = 4 * row + d, b = 4 * col + d;
                output[a] += (float)(weight * v[b]);
                center += weight * v[b] * dy[a];
                dv[b] += (float)(weight * dy[a]);
            }
            for (int col = 0; col < n; ++col)
            {
                double difference = -center;
                for (int d = 0; d < 4; ++d) difference += dy[4 * row + d] * v[4 * col + d];
                double unscaled = difference * (scores[col] / total);
                if (op.Projection == 3) biasGradient[n * row + col] = (float)unscaled;
                double factor = unscaled * scale;
                for (int d = 0; d < 4; ++d)
                {
                    int a = 4 * row + d, b = 4 * col + d;
                    dq[a] += (float)(factor * k[b]);
                    dk[b] += (float)(factor * q[a]);
                }
            }
        }
        List<float[]> inputs = op.Backward ? [dy, q, k, v, output, saved] : [q, k, v];
        if (mask.Length != 0) inputs.Add(mask);
        float[] expected = op.Backward ? op.Projection switch { 0 => dq, 1 => dk, 2 => dv, _ => biasGradient }
            : op.Projection == 0 ? output : saved;
        return ([.. inputs.Select(Bytes)], Bytes(expected));

        float[] Samples(int stride) => [.. Enumerable.Range(0, 4 * n)
            .Select(i => (float)(((long)i * stride + seed) % 17 - 8) * .125f)];
        static byte[] Bytes(float[] items) => MemoryMarshal.AsBytes(items.AsSpan()).ToArray();
    }
}
