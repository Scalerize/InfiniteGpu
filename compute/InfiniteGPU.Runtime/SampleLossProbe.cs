using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Runtime;

internal readonly record struct SampleLossProbe(LossReduction Reduction, bool Alternative, bool Full)
{
    internal static IEnumerable<SampleLossProbe> Cases(OperationKind kind)
    {
        int alternatives = kind is PoissonLoss or KullbackLeiblerLoss or TripletMarginLoss ? 2 : 1;
        foreach (var reduction in Enum.GetValues<LossReduction>())
        for (int i = 0; i < alternatives; ++i)
        {
            yield return new(reduction, i != 0, false);
            if (kind == PoissonLoss) yield return new(reduction, i != 0, true);
        }
    }

    internal TensorRegion Build(OperationKind kind, int side)
    {
        float margin = kind is HingeEmbeddingLoss or MarginRankingLoss or CosineEmbeddingLoss or TripletMarginLoss ? .5f : 0;
        var op = new SampleLoss(kind, Reduction, margin, kind is PoissonLoss or TripletMarginLoss ? .125f : 0,
            logTarget: kind == KullbackLeiblerLoss && Alternative, logInput: kind == PoissonLoss && Alternative,
            full: Full, swap: kind == TripletMarginLoss && Alternative);
        var matrix = new TensorSpec(ScalarType.Float32, [2, side]);
        TensorSpec[] inputs = kind switch
        {
            CosineEmbeddingLoss => [matrix, matrix, new(ScalarType.Float32, [2])],
            MarginRankingLoss or TripletMarginLoss => [matrix, matrix, matrix],
            SoftMarginGradient => [Reduction == LossReduction.None ? matrix : new(ScalarType.Float32, []), matrix, matrix],
            _ => [matrix, matrix]
        };
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (SampleLoss)program.Steps[0].Operation;
        var x = Enumerable.Range(0, 2 * side).Select(i => ((i + seed) % 13 - 6) * .125f).ToArray();
        if (op.Kind == PoissonLoss && !op.LogInput)
            for (int i = 0; i < x.Length; ++i) x[i] = Math.Abs(x[i]);
        var y = Enumerable.Range(0, x.Length).Select(i => op.Kind switch
        {
            BinaryLogitsLoss => (i % 3) * .5f,
            PoissonLoss => (float)(i % 4),
            KullbackLeiblerLoss when !op.LogTarget => (i % 3) * .25f,
            SoftMarginLoss or SoftMarginGradient or HingeEmbeddingLoss => (i % 2) * 2f - 1,
            _ => ((i * 3 + seed) % 11 - 5) * .125f
        }).ToArray();
        var z = Enumerable.Range(0, op.Kind == CosineEmbeddingLoss ? 2 : x.Length)
            .Select(i => op.Kind == TripletMarginLoss ? (i % 5) * .25f : (i % 2) * 2f - 1).ToArray();
        var terms = new double[op.Embeddings ? 2 : x.Length];
        var grad = Enumerable.Range(0, op.Reduction == LossReduction.None ? x.Length : 1)
            .Select(i => .25f * (1 + i % 4)).ToArray();
        byte[][] inputs = op.Gradient ? [Bytes(grad), Bytes(x), Bytes(y)] :
            op.Accepts(3) ? [Bytes(x), Bytes(y), Bytes(z)] : [Bytes(x), Bytes(y)];
        for (int i = 0; i < terms.Length; ++i)
        {
            double a = x[i], b = y[i];
            terms[i] = op.Kind switch
            {
                BinaryLogitsLoss => Math.Log(1 + Math.Exp(a)) - b * a,
                SoftMarginLoss => Math.Log(1 + Math.Exp(-a * b)),
                SoftMarginGradient => -b * grad[i % grad.Length] / (1 + Math.Exp(a * b)) /
                    (op.Reduction == LossReduction.Mean ? x.Length : 1),
                HingeEmbeddingLoss => b == 1 ? a : Math.Max(0, op.Margin - a),
                MarginRankingLoss => Math.Max(0, op.Margin - z[i] * (a - b)),
                KullbackLeiblerLoss => op.LogTarget ? Math.Exp(b) * (b - a) : b == 0 ? 0 : b * (Math.Log(b) - a),
                PoissonLoss => (op.LogInput ? Math.Exp(a) - b * a : a - b * Math.Log(a + op.Epsilon))
                    + (op.Full && b > 1 ? b * (Math.Log(b) - 1) + .5 * Math.Log(Math.Tau * b) : 0),
                _ => Embedding(i)
            };
        }
        float[] result = op.Reduction == LossReduction.None || op.Gradient
            ? [.. terms.Select(t => (float)t)]
            : [(float)(op.Reduction == LossReduction.Mean ? terms.Average() : terms.Sum())];
        return (inputs, Bytes(result));

        double Embedding(int row)
        {
            double ab = 0, ac = 0, bc = 0;
            for (int j = row * side; j < (row + 1) * side; ++j)
            {
                if (op.Kind == CosineEmbeddingLoss)
                {
                    ab += x[j] * y[j];
                    ac += x[j] * x[j];
                    bc += y[j] * y[j];
                }
                else
                {
                    ab += Math.Pow(x[j] - y[j] + op.Epsilon, 2);
                    ac += Math.Pow(x[j] - z[j] + op.Epsilon, 2);
                    bc += Math.Pow(y[j] - z[j] + op.Epsilon, 2);
                }
            }
            if (op.Kind == TripletMarginLoss)
                return Math.Max(0, op.Margin + Math.Sqrt(ab) - Math.Sqrt(op.Swap ? Math.Min(ac, bc) : ac));
            double cosine = ab / Math.Sqrt((ac + 1e-12) * (bc + 1e-12));
            return z[row] == 1 ? 1 - cosine : Math.Max(0, cosine - op.Margin);
        }

        static byte[] Bytes(float[] items) => MemoryMarshal.AsBytes(items.AsSpan()).ToArray();
    }
}
