using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    internal static TensorSpec Shape(ProbabilityLoss loss, TensorSpec[] inputs)
    {
        if (!loss.Accepts(inputs.Length)) throw Incompatible();
        int slot = loss.Gradient ? 1 : 0;
        var sample = inputs[slot];
        if (sample.Type != ScalarType.Float32 || !sample.Matches(inputs[slot + 1]) ||
            loss.Weighted && !sample.Matches(inputs[^1])) throw Incompatible();
        var result = loss.Reduction == LossReduction.None ? sample : new TensorSpec(ScalarType.Float32, []);
        if (!loss.Gradient) return result;
        if (!result.Matches(inputs[0])) throw Incompatible();
        return sample;
    }

    private static void Probability(ProbabilityLoss loss, TensorSpec[] inputs,
        ReadOnlyMemory<byte>[] data, TensorSpec output, Span<byte> bytes, CancellationToken token)
    {
        if (!output.Matches(Shape(loss, inputs))) throw Incompatible();
        int slot = loss.Gradient ? 1 : 0;
        var probabilities = Floats(data[slot]);
        var labels = Floats(data[slot + 1]);
        var weights = loss.Weighted ? Floats(data[^1]) : default;
        var result = MemoryMarshal.Cast<byte, float>(bytes);
        if (loss.Gradient)
        {
            ProbabilityGradient(loss, probabilities, labels, Floats(data[0]), weights, result, token);
            return;
        }

        // Match the native range check before writing any part of the destination.
        int i = 0;
        if (Vector.IsHardwareAccelerated)
            for (; i <= probabilities.Length - Vector<float>.Count; i += Vector<float>.Count)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                if (!Valid(new Vector<float>(probabilities[i..])) || !Valid(new Vector<float>(labels[i..])))
                    throw Incompatible();
            }
        for (; i < probabilities.Length; ++i)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            if (!(probabilities[i] is >= 0 and <= 1 && labels[i] is >= 0 and <= 1)) throw Incompatible();
        }

        double sum = 0;
        for (i = 0; i < probabilities.Length; ++i)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            float p = probabilities[i], y = labels[i];
            // The loss floors each logarithm independently. Using the small-x
            // expansion avoids rounding 1 - p to 1 for tiny positive p.
            float logInverse = p < .0001f ? -p * (1f + .5f * p) : MathF.Max(-100f, (float)Math.Log(1d - p));
            float value = (y - 1f) * logInverse - y * MathF.Max(-100f, MathF.Log(p));
            if (!weights.IsEmpty) value *= weights[i];
            if (loss.Reduction == LossReduction.None) result[i] = value;
            else sum += value;
        }
        if (loss.Reduction != LossReduction.None)
            result[0] = (float)(loss.Reduction == LossReduction.Sum ? sum : sum / probabilities.Length);
        token.ThrowIfCancellationRequested();

        static bool Valid(Vector<float> x) =>
            Vector.GreaterThanOrEqualAll(x, Vector<float>.Zero) && Vector.LessThanOrEqualAll(x, Vector<float>.One);
    }

    private static ReadOnlySpan<float> Floats(ReadOnlyMemory<byte> data) => MemoryMarshal.Cast<byte, float>(data.Span);

    private static void ProbabilityGradient(ProbabilityLoss loss, ReadOnlySpan<float> p, ReadOnlySpan<float> y,
        ReadOnlySpan<float> gradient, ReadOnlySpan<float> weights, Span<float> dst, CancellationToken token)
    {
        const float epsilon = 1e-12f;
        bool reduce = loss.Reduction != LossReduction.None;
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var floor = new Vector<float>(epsilon);
            var count = new Vector<float>(p.Length);
            var seed = new Vector<float>(gradient[0]);
            for (; i <= p.Length - Vector<float>.Count; i += Vector<float>.Count)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                var input = new Vector<float>(p[i..]);
                var divisor = (Vector<float>.One - input) * input;
                divisor = Vector.ConditionalSelect(Vector.LessThan(divisor, floor), floor, divisor);
                var cotangent = reduce ? seed : new Vector<float>(gradient[i..]);
                var value = cotangent * (input - new Vector<float>(y[i..])) / divisor;
                if (!weights.IsEmpty) value *= new Vector<float>(weights[i..]);
                if (loss.Reduction == LossReduction.Mean) value /= count;
                value.CopyTo(dst[i..]);
            }
        }
        for (; i < p.Length; ++i)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            float value = gradient[reduce ? 0 : i] * (p[i] - y[i]) / MathF.Max(epsilon, (1f - p[i]) * p[i]);
            if (!weights.IsEmpty) value *= weights[i];
            if (loss.Reduction == LossReduction.Mean) value /= p.Length;
            dst[i] = value;
        }
        token.ThrowIfCancellationRequested();
    }
}
