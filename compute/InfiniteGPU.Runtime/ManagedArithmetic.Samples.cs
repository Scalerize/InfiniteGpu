using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    internal static TensorSpec SampleShape(SampleTransform op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length) || inputs[^1].Type != (op.Wide ? ScalarType.Int64 : ScalarType.Int32) ||
            inputs[^1].Dimensions.Length > 8 ||
            op.Law == SampleLaw.Gaussian && inputs[^1].Bytes % (16 * sizeof(int)) != 0)
            throw Incompatible();
        var dims = inputs[^1].Dimensions.AsSpan();
        if (op.Law >= SampleLaw.Multinomial)
            return DrawReservation.Shape(op,inputs);
        if (op.Law == SampleLaw.Permutation && dims is not [>= 1 and <= SampleTransform.MaximumPermutation] ||
            op.Law == SampleLaw.LogNormal && inputs[^1].Bytes > SampleTransform.MaximumLogNormals * sizeof(double))
            throw Incompatible();
        for (int i = 0; i < op.Parameters; i++)
        {
            if (i == 1 && op.Source == SampleInputs.LikeLimit)
            {
                if (inputs[i].Type != ScalarType.Int64 || !inputs[i].Dimensions.IsEmpty) throw Incompatible();
                continue;
            }
            if (!dims.SequenceEqual(inputs[i].Dimensions.AsSpan()) ||
                inputs[i].Type != ScalarType.Float32 && !(op.Source == SampleInputs.Like &&
                    inputs[i].Type == ScalarType.Int64 && op.Type == ScalarType.Int64))
                throw Incompatible();
        }
        return new(op.Type, dims);
    }

    // Independent sequential swaps depend on previous lanes. The final zero
    // sentinel binds the vector to exactly N-1 reserved residues.
    private static void PermuteIndices(ReadOnlySpan<int> offsets, Span<long> result)
    {
        if (offsets[^1] != 0) throw new InvalidDataException("Unexpected trailing permutation draw.");
        for (int i = 0; i < result.Length; ++i) result[i] = i;
        for (int i = 0; i < offsets.Length - 1; ++i)
        {
            if ((uint)offsets[i] >= offsets.Length - i) throw new InvalidDataException("Permutation draw out of range.");
            int j = i + offsets[i];
            (result[i], result[j]) = (result[j], result[i]);
        }
    }

    private static void TransformWords(SampleTransform op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Span<byte> result, CancellationToken token)
    {
        if (!SampleShape(op, inputs).Matches(output)) throw Incompatible();
        var words = MemoryMarshal.Cast<byte, int>(data[^1].Span);
        var floats = MemoryMarshal.Cast<byte, float>(result);
        if (op.Law >= SampleLaw.Multinomial)
        {
            DrawReservation.Transform(op,inputs,data,result,token);
            return;
        }
        if (op.Law == SampleLaw.Permutation)
        {
            PermuteIndices(words, MemoryMarshal.Cast<byte, long>(result));
            return;
        }
        if (op.Law is SampleLaw.RandomActivation or SampleLaw.RandomSlope)
        {
            var raw = MemoryMarshal.Cast<byte,long>(data[^1].Span);
            var x = MemoryMarshal.Cast<byte,float>(data[0].Span);
            int used = 0;
            double upper = op.Second == 1f / 3 ? 1d / 3 : op.Second;
            for (int i = 0; i < x.Length; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                float slope = 1;
                if (x[i] <= 0)
                {
                    long sample = raw[used++];
                    if ((ulong)sample >= SampleTransform.WideResolution)
                        throw new InvalidDataException("Invalid slope sample.");
                    slope = (float)(sample * (1d / SampleTransform.WideResolution) * (upper - op.First) + op.First);
                }
                floats[i] = op.Law == SampleLaw.RandomSlope ? slope : x[i] <= 0 ? x[i] * slope : x[i];
            }
            if (raw[used..].ContainsAnyExcept(0L)) throw new InvalidDataException("Unexpected unused slope draws.");
            return;
        }
        if (op.Law == SampleLaw.LogNormal)
        {
            // These are the standard CPU normal draws, including any value left
            // in the generator's Box-Muller cache. Round only after exponentiation.
            var normal = MemoryMarshal.Cast<byte, double>(data[^1].Span);
            for (int i = 0; i < normal.Length; ++i)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                if (!double.IsFinite(normal[i])) throw new InvalidDataException("Invalid normal word.");
                floats[i] = (float)Math.Exp(normal[i] * op.Second + op.First);
            }
            return;
        }
        if (op.Wide)
        {
            TransformWide(op, MemoryMarshal.Cast<byte, long>(data[^1].Span), floats, token);
            return;
        }
        if (op.Law is SampleLaw.Bernoulli or SampleLaw.FloatInteger or SampleLaw.TensorInteger)
        {
            TransformDiscrete(op, data, words, floats, token);
            return;
        }
        const float unit = 1f / SampleTransform.Resolution;
        int offset = 0;
        if (op.Law == SampleLaw.Gaussian)
        {
            ReadOnlySpan<float> means = op.Source is SampleInputs.Means or SampleInputs.Both
                ? MemoryMarshal.Cast<byte, float>(data[0].Span) : default;
            ReadOnlySpan<float> deviations = op.Source is SampleInputs.Deviations or SampleInputs.Both
                ? MemoryMarshal.Cast<byte, float>(data[^2].Span) : default;
            // Pinned CPU layout. Each consecutive block consumes eight radii and
            // eight angles, with cosine and sine samples in separate halves.
            for (; offset < words.Length; offset += 16)
            {
                if ((offset & 1023) == 0) token.ThrowIfCancellationRequested();
                for (int lane = 0; lane < 8; ++lane)
                {
                    int i = offset + lane, j = i + 8;
                    float a = Unit(words[i]), b = Unit(words[j]);
                    float radius = MathF.Sqrt(-2f * MathF.Log(1f - a));
                    var (sin, cos) = MathF.SinCos(MathF.Tau * b);
                    floats[i] = Shift(radius * cos, i, op, means, deviations);
                    floats[j] = Shift(radius * sin, j, op, means, deviations);
                }
            }
            return;
        }
        if (op.Law == SampleLaw.Integer)
        {
            var integers = MemoryMarshal.Cast<byte, long>(result);
            int start = (int)op.First, mask = (int)op.Second - start - 1;
            if (Vector.IsHardwareAccelerated && words.Length >= Vector<int>.Count)
            {
                var highBits = new Vector<int>(~(SampleTransform.Resolution - 1));
                var lowBits = new Vector<int>(mask);
                var origin = new Vector<int>(start);
                for (; offset <= words.Length - Vector<int>.Count; offset += Vector<int>.Count)
                {
                    if ((offset & 4095) == 0) token.ThrowIfCancellationRequested();
                    var raw = new Vector<int>(words[offset..]);
                    if (!Vector.EqualsAll(raw & highBits, Vector<int>.Zero)) throw Incompatible();
                    var value = (raw & lowBits) + origin;
                    if (op.Type == ScalarType.Int64)
                    {
                        Vector.WidenLower(value).CopyTo(integers[offset..]);
                        Vector.WidenUpper(value).CopyTo(integers[(offset + Vector<long>.Count)..]);
                    }
                    else Vector.ConvertToSingle(value).CopyTo(floats[offset..]);
                }
            }
            for (; offset < words.Length; ++offset)
            {
                if ((offset & 4095) == 0) token.ThrowIfCancellationRequested();
                int word = words[offset];
                if ((uint)word >= SampleTransform.Resolution) throw Incompatible();
                int value = start + (word & mask);
                if (op.Type == ScalarType.Int64) integers[offset] = value;
                else floats[offset] = value;
            }
            return;
        }

        float range = (op.Second - op.First) * unit;
        if (Vector.IsHardwareAccelerated && words.Length >= Vector<int>.Count && float.IsNormal(range))
        {
            var factor = new Vector<float>(range);
            var bias = new Vector<float>(op.First);
            var high = new Vector<int>(~(SampleTransform.Resolution - 1));
            for (; offset <= words.Length - Vector<int>.Count; offset += Vector<int>.Count)
            {
                if ((offset & 4095) == 0) token.ThrowIfCancellationRequested();
                var block = new Vector<int>(words[offset..]);
                if (!Vector.EqualsAll(block & high, Vector<int>.Zero)) throw Incompatible();
                (Vector.ConvertToSingle(block) * factor + bias).CopyTo(floats[offset..]);
            }
        }
        for (; offset < words.Length; ++offset)
        {
            if ((offset & 4095) == 0) token.ThrowIfCancellationRequested();
            floats[offset] = Unit(words[offset]) * (op.Second - op.First) + op.First;
        }

        static float Unit(int word) => (uint)word < SampleTransform.Resolution
            ? word * unit : throw Incompatible();

        static float Shift(float z, int index, SampleTransform sample, ReadOnlySpan<float> means,
            ReadOnlySpan<float> deviations)
        {
            float scale = deviations.IsEmpty ? sample.Second : deviations[index];
            if (!float.IsFinite(scale) || scale < 0) throw Incompatible();
            return z * scale + (means.IsEmpty ? sample.First : means[index]);
        }
    }
}
