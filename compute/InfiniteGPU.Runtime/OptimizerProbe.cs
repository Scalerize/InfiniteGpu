using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class OptimizerProbe
{
    internal static IEnumerable<ProbeKind> Cases()
    {
        foreach (var family in Enum.GetValues<OptimizerFamily>())
        foreach (bool tensorRate in new[] { false, true })
        for (int port = 0; port < OptimizerProjection.PortCount(family, tensorRate); ++port)
            yield return new(OperationKind.OptimizerStep, ScalarType.Float32)
                { Update = family, TensorRate = tensorRate, NormalizationPort = port };
    }

    private static OptimizerProjection Operation(ProbeKind kind)
    {
        var family = kind.Update!.Value;
        bool sgd = family == OptimizerFamily.Sgd, adam = family is OptimizerFamily.Adam or OptimizerFamily.AdamW;
        return new(family, kind.NormalizationPort, kind.TensorRate, kind.TensorRate ? 0 : .25f,
            .125f, sgd ? .5f : 0, 0, sgd ? 0 : .125f, kind.TensorRate, false, sgd,
            adam ? .5f : 0, adam ? .75f : 0, family == OptimizerFamily.Adagrad ? .25f : 0);
    }

    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var op = Operation(kind);
        TensorSpec matrix = new(ScalarType.Float32, [2,side]);
        TensorSpec scalar = new(ScalarType.Float32, []);
        var inputs = Enumerable.Repeat(matrix, op.Parameters).ToList();
        if (op.Family != OptimizerFamily.Sgd) inputs[^1] = scalar;
        if (op.TensorRate) inputs.Add(scalar);
        return new(inputs.ToArray(), [new(op, [.. Enumerable.Range(0, inputs.Count)])], [inputs.Count], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(ProbeKind kind, int side, int seed)
    {
        var f = kind.Update!.Value;
        int n = 2 * side;
        float[] p = [.. Enumerable.Range(0, n).Select(i => (i % 5 - 2) * .5f)];
        float[] g = [.. Enumerable.Range(0, n).Select(i => ((seed % 7 + i) % 9 - 4) * .25f)];
        static byte[] Raw(float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        byte[] Filled(float value) => Raw([.. Enumerable.Repeat(value, n)]);
        List<byte[]> inputs = [Raw(p),Raw(g),Filled(.25f)];
        if (f is OptimizerFamily.Adam or OptimizerFamily.AdamW) inputs.AddRange([Filled(.5f),Filled(.625f)]);
        if (f != OptimizerFamily.Sgd) inputs.Add(Raw([2]));
        if (kind.TensorRate) inputs.Add(Raw([.25f]));

        float[] expected = new float[n];
        int port = kind.NormalizationPort;
        if (port == 1 || f == OptimizerFamily.Adagrad && port == 3)
            return ([.. inputs], inputs[port].ToArray());
        for (int i = 0; i < n; ++i)
        {
            double w = p[i], d = kind.TensorRate ? -g[i] : g[i];
            if (f == OptimizerFamily.AdamW) w *= .96875;
            else d += w * .125;
            double m = .125 + .5 * d;
            double v = .375 + .25 * d * d;
            double largest = Math.Max(.625, v);
            double squares = .25 + d * d;
            expected[i] = (float)(f switch
            {
                OptimizerFamily.Sgd => port == 2 ? d + .125 : w - .25 * (d + .5 * (d + .125)),
                OptimizerFamily.Adagrad => port == 2 ? squares : w - .2 * d / (Math.Sqrt(squares) + .125),
                _ => port switch { 2 => m, 3 => v, 4 => largest, _ => w - m / 3 / (Math.Sqrt(largest / .4375) + .125) }
            });
        }
        return ([.. inputs], Raw(expected));
    }
}
