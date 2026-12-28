using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    private static void TransformWide(SampleTransform op, ReadOnlySpan<long> units, Span<float> output,
        CancellationToken token)
    {
        double first = op.First;
        if (op.Law == SampleLaw.Bernoulli)
        {
            BernoulliWide(units, output, first, token);
            return;
        }
        double logarithm = op.Law == SampleLaw.Geometric ? double.LogP1(-first) : 0;
        for (int i = 0; i < units.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            long raw = units[i];
            if ((ulong)raw >= SampleTransform.WideResolution)
                throw new InvalidDataException("A double-precision draw must contain at most 53 bits.");
            double u = raw * (1d / SampleTransform.WideResolution);
            output[i] = op.Law switch
            {
                SampleLaw.Cauchy => (float)(first + op.Second * Math.Tan(Math.PI * (u - .5))),
                SampleLaw.Exponential => (float)((-1d / first) * double.LogP1(-u)),
                SampleLaw.Geometric => (float)Math.Ceiling(Math.Log(u) / logarithm),
                _ => throw Incompatible()
            };
        }
    }

    private static void BernoulliWide(ReadOnlySpan<long> units, Span<float> result, double p,
        CancellationToken token)
    {
        // For a 53-bit draw k and a fixed p the strict test k / 2^53 < p
        // is exactly k < ceil(p * 2^53), including p = 0, 1 and subnormals.
        long boundary = (long)Math.Ceiling(p * SampleTransform.WideResolution);
        int i = 0;
        if (Vector.IsHardwareAccelerated && units.Length >= Vector<int>.Count)
        {
            var cutoff = new Vector<long>(boundary);
            var highBits = new Vector<long>(~(SampleTransform.WideResolution - 1));
            var one = Vector.AsVectorInt32(Vector<float>.One);
            for (; i <= units.Length - Vector<int>.Count; i += Vector<int>.Count)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var lo = new Vector<long>(units[i..]);
                var hi = new Vector<long>(units[(i + Vector<long>.Count)..]);
                if (!Vector.EqualsAll((lo | hi) & highBits, Vector<long>.Zero)) throw InvalidWord();
                var selected = Vector.Narrow(Vector.LessThan(lo, cutoff), Vector.LessThan(hi, cutoff));
                Vector.AsVectorSingle(selected & one).CopyTo(result[i..]);
            }
        }
        for (; i < units.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            long raw = units[i];
            if ((ulong)raw >= SampleTransform.WideResolution) throw InvalidWord();
            result[i] = raw < boundary ? 1f : 0f;
        }
        static InvalidDataException InvalidWord() => new("A Bernoulli draw must contain at most 53 bits.");
    }

    private static void TransformDiscrete(SampleTransform op, ReadOnlyMemory<byte>[] data, ReadOnlySpan<int> words,
        Span<float> output, CancellationToken token)
    {
        bool probability = op.Law == SampleLaw.Bernoulli;
        int range = op.Law == SampleLaw.FloatInteger ? SampleTransform.Resolution + 1 : SampleTransform.Resolution;
        int mask = range - 1;
        if (op.Law == SampleLaw.TensorInteger)
        {
            long high = MemoryMarshal.Read<long>(data[1].Span);
            if (high is < 1 or > SampleTransform.Resolution || !long.IsPow2(high))
                throw new InvalidDataException("Integer draws require a power-of-two scalar upper bound.");
            mask = (int)high - 1;
        }
        var probabilities = probability ? MemoryMarshal.Cast<byte, float>(data[^2].Span) : default;
        int i = 0;
        if (Vector.IsHardwareAccelerated && words.Length >= Vector<int>.Count)
        {
            var limit = new Vector<int>(range);
            var lowBits = new Vector<int>(mask);
            var factor = new Vector<float>(1f / SampleTransform.Resolution);
            for (; i <= words.Length - Vector<int>.Count; i += Vector<int>.Count)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var raw = new Vector<int>(words[i..]);
                if (Vector.LessThanAny(raw, Vector<int>.Zero) || !Vector.LessThanAll(raw, limit)) throw InvalidDraw();
                if (probability)
                {
                    var p = new Vector<float>(probabilities[i..]);
                    if (!Vector.GreaterThanOrEqualAll(p, Vector<float>.Zero) || !Vector.LessThanOrEqualAll(p, Vector<float>.One))
                        throw InvalidDraw();
                    var match = Vector.LessThan(Vector.ConvertToSingle(raw) * factor, p);
                    Vector.ConditionalSelect(match, Vector<float>.One, Vector<float>.Zero).CopyTo(output[i..]);
                }
                else Vector.ConvertToSingle(op.Law == SampleLaw.TensorInteger ? raw & lowBits : raw).CopyTo(output[i..]);
            }
        }
        for (; i < words.Length; ++i)
        {
            if ((uint)words[i] >= (uint)range) throw InvalidDraw();
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (probability)
            {
                float p = probabilities[i];
                if (!(p >= 0f && p <= 1f)) throw InvalidDraw();
                output[i] = words[i] * (1f / SampleTransform.Resolution) < p ? 1 : 0;
            }
            else output[i] = op.Law == SampleLaw.TensorInteger ? words[i] & mask : words[i];
        }

        static InvalidDataException InvalidDraw() => new("Invalid distribution word or probability.");
    }
}
