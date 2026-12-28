using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly record struct ClassLossProbe(
    LossReduction Reduction, bool Weighted, bool ReturnWeight, bool NegativeIgnoredZero = false)
{
    internal static bool Supports(OperationKind kind) =>
        kind is OperationKind.SoftmaxCrossEntropyLoss or OperationKind.NegativeLogLikelihoodLoss or
            OperationKind.NegativeLogLikelihoodGradient;

    internal static IEnumerable<ClassLossProbe> Cases(OperationKind kind)
    {
        foreach (bool weighted in new[] { false, true })
        {
            yield return new(LossReduction.Mean, weighted, false);
            if (kind == OperationKind.NegativeLogLikelihoodGradient) continue;
            yield return new(LossReduction.Sum, weighted, false);
            yield return new(LossReduction.None, weighted, false);
            yield return new(LossReduction.None, weighted, false, NegativeIgnoredZero: true);
            if (kind == OperationKind.NegativeLogLikelihoodLoss)
                yield return new(LossReduction.Mean, weighted, true);
        }
    }

    internal TensorRegion Build(OperationKind kind, int side)
    {
        int rows = side * side / 4;
        var op = new ClassIndexLoss(kind, Reduction, -100, Weighted, ReturnWeight, NegativeIgnoredZero);
        var inputs = new List<TensorSpec>();
        if (op.Gradient) inputs.Add(new(ScalarType.Float32, []));
        inputs.Add(new(ScalarType.Float32, [rows, 4]));
        inputs.Add(new(ScalarType.Int64, [rows]));
        if (Weighted) inputs.Add(new(ScalarType.Float32, [4]));
        if (op.Gradient) inputs.Add(new(ScalarType.Float32, []));
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Count)])], [inputs.Count], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion region, int seed)
    {
        var op = (ClassIndexLoss)region.Steps[0].Operation;
        var data = region.Values.Take(region.InputCount).Select(spec => new byte[spec.Bytes]).ToArray();
        var scores = MemoryMarshal.Cast<byte, float>(data[op.Scores]);
        var labels = MemoryMarshal.Cast<byte, long>(data[op.Labels]);
        var result = new byte[region.Values[^1].Bytes];
        var output = MemoryMarshal.Cast<byte, float>(result);
        Span<float> weights = stackalloc float[4];
        for (int c = 0; c < weights.Length; ++c) weights[c] = op.Weighted ? .5f * (c + 1) : 1f;
        if (op.Weighted) weights.CopyTo(MemoryMarshal.Cast<byte, float>(data[op.Weights]));
        double sum = 0;
        float mass = 0;
        for (int i = 0; i < labels.Length; ++i)
        {
            int label = (i + seed) % 4;
            bool ignored = (i + seed) % 7 == 0;
            labels[i] = ignored ? -100 : label;
            double normalizer = 0;
            for (int j = 0; j < 4; ++j)
            {
                float score = -.25f * (1 + (i + j + seed) % 5);
                scores[4 * i + j] = score;
                if (op.Logits) normalizer += Math.Exp(score);
            }
            if (ignored)
            {
                if (op.NegativeIgnoredZero) output[i] = -0f;
                continue;
            }
            mass += weights[label];
            double loss = ((op.Logits ? Math.Log(normalizer) : 0) - scores[4 * i + label]) * weights[label];
            if (op.Reduction == LossReduction.None) output[i] = (float)loss;
            else sum += loss;
        }
        if (op.Gradient)
        {
            BitConverter.TryWriteBytes(data[0], 1.5f);
            BitConverter.TryWriteBytes(data[^1], mass);
            for (int i = 0; i < labels.Length; ++i)
                if (labels[i] is >= 0 and < 4)
                    output[4 * i + (int)labels[i]] = -1.5f / mass * weights[(int)labels[i]];
        }
        else if (op.ReturnWeight) output[0] = mass;
        else if (op.Reduction != LossReduction.None)
            output[0] = (float)(op.Reduction == LossReduction.Mean ? sum / mass : sum);
        return (data, result);
    }
}
