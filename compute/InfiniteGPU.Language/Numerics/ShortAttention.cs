using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>One valid prefix per query. Accumulate in FP64 for reproducible short CPU
/// sequences without materializing a repeated KV head or a three-dimensional score tensor.</summary>
internal static class ShortAttention
{
    // Prefer the native parallel kernel once there is enough work to amortize dispatch.
    // The limit counts actual causal dot products, independent of the model or vocabulary.
    internal static bool Prefer(TransformerShape model, int rows, int columns)
    {
        if (!Vector.IsHardwareAccelerated || columns > 128 || model.HeadWidth > 256) return false;
        long products = (long)rows * (2 * columns + 1 - rows) / 2;
        return products * model.QueryWidth <= (rows == 1 ? 10 * 1024 : 80 * 1024);
    }

    internal static Tensor Forward(Tensor queries, Tensor keys, Tensor values, TransformerShape model, int window,
        CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        int count = checked((int)queries.size(1)), columns = checked((int)keys.size(1));
        var output = empty(count, model.QueryWidth, ScalarType.Float32, CPU);
        var q = Features(queries.contiguous());
        var k = Features(keys.contiguous());
        var v = Features(values.contiguous());
        var y = Features(output);
        int d = model.HeadWidth;
        int length = checked(columns + d);
        Span<double> scratch = length <= 512 ? stackalloc double[length] : new double[length];
        var scores = scratch[..columns];
        var buffer = scratch[columns..];
        double scale = 1.0 / Math.Sqrt(d);
        double cap = model.Residuals?.AttentionCap ?? 0;
        for (int h = 0; h < model.Heads; ++h)
        {
            ct.ThrowIfCancellationRequested();
            int group = h / (model.Heads / model.KeyValueHeads);
            for (int i = 0; i < count; ++i)
            {
                int end = columns - count + i + 1;
                int first = window > 0 ? Math.Max(0, end - window) : 0;
                var row = q.Slice((h * count + i) * d, d);
                var destination = y.Slice(i * model.QueryWidth + h * d, d);
                int offset = (group * columns + first) * d;
                if (end == first + 1)
                {
                    v.Slice(offset, d).CopyTo(destination);
                    continue;
                }
                var logits = scores[..(end - first)];
                double peak = double.NegativeInfinity;
                for (int j = 0; j < logits.Length; ++j)
                {
                    double score = Dot(row, k.Slice(offset + j * d, d)) * scale;
                    if (cap > 0) score = Math.Tanh(score / cap) * cap;
                    peak = Math.Max(peak, score);
                    logits[j] = score;
                }
                double total = 0;
                buffer.Clear();
                for (int j = 0; j < logits.Length; ++j)
                {
                    double weight = Math.Exp(logits[j] - peak);
                    total += weight;
                    Accumulate(v.Slice(offset + j * d, d), weight, buffer);
                }
                Normalize(buffer, total, destination);
            }
        }
        return output.MoveToOuterDisposeScope();
    }

    private static Span<float> Features(Tensor data) => MemoryMarshal.Cast<byte, float>(data.bytes);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Normalize(ReadOnlySpan<double> source, double total, Span<float> target)
    {
        var inverse = new Vector<double>(1.0 / total);
        int i = 0;
        for (; i <= source.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            var a = new Vector<double>(source[i..]);
            var b = new Vector<double>(source[(i + Vector<double>.Count)..]);
            Vector.Narrow(a * inverse, b * inverse).CopyTo(target[i..]);
        }
        for (; i < source.Length; i++) target[i] = (float)(source[i] / total);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static double Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var lo = Vector<double>.Zero;
        var hi = Vector<double>.Zero;
        int j = 0;
        for (; j <= a.Length - Vector<float>.Count; j += Vector<float>.Count)
        {
            Vector.Widen(new Vector<float>(a[j..]), out var x, out var y);
            Vector.Widen(new Vector<float>(b[j..]), out var u, out var v);
            lo = Vector.MultiplyAddEstimate(x, u, lo);
            hi = Vector.MultiplyAddEstimate(y, v, hi);
        }
        double sum = Vector.Sum(lo + hi);
        for (; j < a.Length; ++j) sum += (double)a[j] * b[j];
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Accumulate(ReadOnlySpan<float> source, double scale, Span<double> target)
    {
        int j = 0;
        var weight = new Vector<double>(scale);
        for (; j <= source.Length - Vector<float>.Count; j += Vector<float>.Count)
        {
            Vector.Widen(new Vector<float>(source[j..]), out var a, out var b);
            var pair = target[j..];
            Vector.MultiplyAddEstimate(a, weight, new Vector<double>(pair)).CopyTo(pair);
            var tail = pair[Vector<double>.Count..];
            Vector.MultiplyAddEstimate(b, weight, new Vector<double>(tail)).CopyTo(tail);
        }
        for (; j < source.Length; ++j) target[j] += scale * source[j];
    }
}
