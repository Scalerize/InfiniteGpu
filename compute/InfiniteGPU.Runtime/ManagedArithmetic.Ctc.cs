using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    private static void Align(CtcAlignment op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data, TensorSpec outputSpec,
        Span<byte> result,
        CancellationToken token)
    {
        var shape = new CtcLayout(op, inputs);
        if (!outputSpec.Matches(shape.Output)) throw Incompatible();
        for (int i = 0; i < inputs.Length; ++i)
            if (inputs[i].Bytes != data[i].Length) throw Incompatible();
        int p = op.Gradient ? 1 : 0;
        var scores = MemoryMarshal.Cast<byte, float>(data[p].Span);
        var labels = CtcIntegers(op.Packed, data[p + 1].Span, token);
        var times = op.LengthTensors ? CtcIntegers(op.Packed, data[p + 2].Span, token) : op.InputLengths.AsSpan();
        var lengths = op.LengthTensors ? CtcIntegers(op.Packed, data[p + 3].Span, token) : op.TargetLengths.AsSpan();
        bool packedGradient = op.Port == CtcPort.PackedGradient;
        for (int b = 0; b < shape.Batch; ++b)
        {
            token.ThrowIfCancellationRequested();
            CtcLayout.Validate(op, times[b], lengths[b], shape.Time, shape.Targets);
            var active = labels.Slice(b * shape.Targets, (int)lengths[b]);
            if (active.ContainsAnyExceptInRange(0L, shape.Classes - 1L) || active.Contains((long)op.Blank))
                throw CtcLayout.Invalid();
            if (op.Packed)
            {
                int minimum = active.Length;
                for (int j = 1; j < active.Length; ++j)
                    if (active[j] == active[j-1]) ++minimum;
                if (minimum > shape.Time) throw CtcLayout.Invalid();
            }
        }

        if (op.Packed)
        {
            var normalized = new float[scores.Length];
            for (int start = 0; start < scores.Length; start += shape.Classes)
            {
                token.ThrowIfCancellationRequested();
                var src = scores.Slice(start, shape.Classes);
                var dst = normalized.AsSpan(start, shape.Classes);
                float max = TensorPrimitives.Max(src);
                TensorPrimitives.Subtract(src, max, dst);
                TensorPrimitives.Exp(dst, dst);
                float partition = TensorPrimitives.Sum((ReadOnlySpan<float>)dst);
                if (!float.IsFinite(partition) || partition < 1) throw CtcLayout.Invalid();
                TensorPrimitives.Subtract(src, max, dst);
                TensorPrimitives.Subtract(dst, MathF.Log(partition), dst);
            }
            scores = normalized;
        }
        float[]? history = packedGradient ? new float[shape.Time * shape.States] : null;

        var output = MemoryMarshal.Cast<byte, float>(result);
        int stride = checked(shape.Batch * shape.Classes);
        var scratch = new float[shape.States];
        float sum = 0;
        for (int b = 0; b < shape.Batch; ++b)
        {
            token.ThrowIfCancellationRequested();
            int time = (int)times[b], length = (int)lengths[b];
            var targets = labels.Slice(b * shape.Targets, length);
            var row = scratch.AsSpan(0, 2 * length + 1);
            int origin = b * shape.Classes;
            if (op.Gradient)
            {
                var likelihood = MemoryMarshal.Cast<byte, float>(data[^2].Span)[b];
                var upstream = MemoryMarshal.Cast<byte, float>(data[0].Span)[b];
                var table = MemoryMarshal.Cast<byte, float>(data[^1].Span).Slice(b * time * row.Length, time * row.Length);
                CtcBackward(op, shape, scores[origin..], targets, row, table, likelihood, upstream, output[origin..], token);
                continue;
            }

            // Right to left updates retain both predecessors from the previous
            // time step. Initialize with the single empty (blank) path.
            row.Fill(float.NegativeInfinity);
            row[0] = 0;
            for (int t = 0; t < time; ++t)
            {
                token.ThrowIfCancellationRequested();
                int start = origin + t * stride;
                for (int s = row.Length - 1; s >= 0; --s)
                {
                    int label = Symbol(targets, op.Blank, s);
                    float stay = row[s];
                    float one = s > 0 ? row[s - 1] : float.NegativeInfinity;
                    float skip = s > 1 && label != Symbol(targets, op.Blank, s - 2)
                        ? row[s - 2] : float.NegativeInfinity;
                    row[s] = LogPaths(stay, one, skip) + scores[start + label];
                }
                if (op.Port == CtcPort.LogAlpha) row.CopyTo(output[((b * time + t) * row.Length)..]);
                if (history != null) row.CopyTo(history.AsSpan(t * row.Length));
            }

            if (op.Port == CtcPort.LogAlpha) continue;
            float loss = -(length == 0 ? row[0] : LogPaths(row[^1], row[^2]));
            if (history != null)
            {
                CtcBackward(op, shape, scores[origin..], targets, row, history, loss, 1, output[origin..], token);
                continue;
            }
            if (op.Port == CtcPort.Loss && op.ZeroInfinity && float.IsPositiveInfinity(loss)) loss = 0;
            if (op.Reduction == LossReduction.None) output[b] = loss;
            else sum += op.Reduction == LossReduction.Mean ? loss / Math.Max(length, 1) : loss;
        }
        if (op.Reduction != LossReduction.None)
            output[0] = op.Reduction == LossReduction.Mean ? sum / shape.Batch : sum;
    }

    private static ReadOnlySpan<long> CtcIntegers(bool packed, ReadOnlySpan<byte> data, CancellationToken token)
    {
        if (!packed) return MemoryMarshal.Cast<byte,long>(data);
        var source = MemoryMarshal.Cast<byte,int>(data);
        long[] result = new long[source.Length];
        for (int i = 0; i < result.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            result[i] = source[i];
        }
        return result;
    }

    private static void CtcBackward(CtcAlignment op, CtcLayout shape, ReadOnlySpan<float> scores,
        ReadOnlySpan<long> labels, Span<float> beta, ReadOnlySpan<float> alpha, float loss, float upstream,
        Span<float> output, CancellationToken token)
    {
        var stride = shape.Batch * shape.Classes;
        Span<float> tile = stackalloc float[CtcLayout.Tile];
        beta.Fill(float.NegativeInfinity);
        for (int t = shape.Time - 1; t >= 0; --t)
        {
            token.ThrowIfCancellationRequested();
            var logits = scores.Slice(t * stride, shape.Classes);
            var grad = output.Slice(t * stride, shape.Classes);
            if (op.ZeroInfinity && float.IsPositiveInfinity(loss))
            {
                grad.Clear();
                continue;
            }
            grad.Fill(float.NegativeInfinity);
            for (int s = 0; s < beta.Length; ++s)
            {
                int label = Symbol(labels, op.Blank, s);
                float tail;
                if (t == shape.Time - 1)
                    tail = s >= beta.Length - 2 ? 0 : float.NegativeInfinity;
                else
                {
                    float one = s + 1 < beta.Length ? beta[s + 1] : float.NegativeInfinity;
                    float skip = s + 2 < beta.Length && label != Symbol(labels, op.Blank, s + 2)
                        ? beta[s + 2] : float.NegativeInfinity;
                    tail = LogPaths(beta[s], one, skip);
                }
                beta[s] = logits[label] + tail;
                grad[label] = LogPaths(grad[label], alpha[t * beta.Length + s] + beta[s]);
            }

            // The vocabulary dimension is contiguous, unlike the trellis.
            // TensorPrimitives selects the hardware width and handles tails.
            for (int i = 0; i < logits.Length; i += CtcLayout.Tile)
            {
                token.ThrowIfCancellationRequested();
                int length = Math.Min(CtcLayout.Tile, logits.Length - i);
                var input = logits.Slice(i, length);
                var values = grad.Slice(i, length);
                if (Vector.IsHardwareAccelerated && length >= Vector<float>.Count)
                {
                    var probability = tile[..length];
                    TensorPrimitives.Exp(input, probability);
                    TensorPrimitives.Add(values, loss, values);
                    TensorPrimitives.Subtract(values, input, values);
                    TensorPrimitives.Exp(values, values);
                    TensorPrimitives.Subtract(probability, values, values);
                    TensorPrimitives.Multiply(values, upstream, values);
                }
                else
                    for (int j = 0; j < length; ++j)
                        values[j] = (MathF.Exp(input[j]) - MathF.Exp(values[j] + loss - input[j])) * upstream;
            }
        }
    }

    private static int Symbol(ReadOnlySpan<long> labels, int blank, int state) =>
        (state & 1) == 0 ? blank : (int)labels[state >> 1];

    private static float LogPaths(float a, float b, float c = float.NegativeInfinity)
    {
        float largest = MathF.Max(a, MathF.Max(b, c));
        if (float.IsNegativeInfinity(largest)) return largest;
        return largest + MathF.Log(MathF.Exp(a - largest) + MathF.Exp(b - largest) + MathF.Exp(c - largest));
    }
}
