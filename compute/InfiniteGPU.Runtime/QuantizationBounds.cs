using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class QuantizationBounds
{
    internal static TensorSpec Shape(QuantizationSearch op, TensorSpec[] inputs)
    {
        if (inputs is not [{ Type: ScalarType.Float32, VariableAxis: null } source] ||
            op.Elements > source.Bytes / sizeof(float)) throw Invalid();
        return new(ScalarType.Float32, [1]);
    }

    internal static (float High, float Low) Find(QuantizationSearch op, ReadOnlySpan<byte> source,
        CancellationToken token, bool vectors = true)
    {
        token.ThrowIfCancellationRequested();
        if (source.Length < op.Elements * sizeof(float)) throw Invalid();
        var values = MemoryMarshal.Cast<byte, float>(source)[..op.Elements];
        float low = values[0], high = low;
        for (int i = 0; i < values.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            float x = values[i];
            if (!float.IsFinite(x) || MathF.Abs(x) > 65504f) throw Invalid();
            if (x < low) low = x;
            if (x > high) high = x;
        }

        // Match the source reduction order and its half-precision rounding
        // points. Only a strict local minimum improves the original interval.
        float left = low, right = high;
        float step = (high - low) / op.Bins;
        float threshold = (float)(op.Bins * (1 - op.Ratio)) * step;
        float levels = (1 << op.Bits) - 1;
        float previous = Loss(values, left, right, levels, token, vectors);
        float best = previous;
        for (int i = 0; left + threshold < right; ++i)
        {
            if (i == op.IterationLimit || left + step <= left || right - step >= right) throw Invalid();
            float raise = Loss(values, left + step, right, levels, token, vectors);
            float lower = Loss(values, left, right - step, levels, token, vectors);
            if (previous < best && previous < raise && previous < lower)
                (best, low, high) = (previous, left, right);
            if (raise < lower) (left, previous) = (left + step, raise);
            else (right, previous) = (right - step, lower);
        }
        return (high, low);
    }

    private static float Loss(ReadOnlySpan<float> values, float low, float high, float levels,
        CancellationToken token, bool vectors)
    {
        token.ThrowIfCancellationRequested();
        low = (float)(Half)low;
        float width = high - low;
        float scale = width == 0 ? 1 : (float)(Half)(width / levels);
        float inverse = scale == 0 ? 1 : 1f / scale;
        float sum = 0;
        int i = 0;
        if (vectors && Vector512.IsHardwareAccelerated)
        {
            var origin = Vector512.Create(low);
            var ceiling = Vector512.Create(levels);
            var blocks = MemoryMarshal.Cast<float, Vector512<float>>(values);
            for (int j = 0; j < blocks.Length; ++j)
            {
                if ((j & 255) == 0) token.ThrowIfCancellationRequested();
                var x = blocks[j];
                var q = Vector512.Round((x - origin) * inverse);
                var y = Vector512.Min(ceiling, Vector512.Max(Vector512<float>.Zero, q)) * scale + origin;
                var error = x - y;
                var square = error * error;
                for (int k = 0; k < Vector512<float>.Count; k++) sum += square[k];
            }
            i = blocks.Length * Vector512<float>.Count;
        }
        if (vectors && Vector.IsHardwareAccelerated)
        {
            var origin = new Vector<float>(low);
            var ceiling = new Vector<float>(levels);
            var blocks = MemoryMarshal.Cast<float, Vector<float>>(values[i..]);
            for (int j = 0; j < blocks.Length; ++j)
            {
                if ((j & 255) == 0) token.ThrowIfCancellationRequested();
                var x = blocks[j];
                var q = Vector.Round((x - origin) * inverse);
                var y = Vector.Min(ceiling, Vector.Max(Vector<float>.Zero, q)) * scale + origin;
                var error = x - y;
                var square = error * error;
                for (int k = 0; k < Vector<float>.Count; k++) sum += square[k];
            }
            i += blocks.Length * Vector<float>.Count;
        }
        for (; i < values.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            float q = Math.Clamp(MathF.Round((values[i] - low) * inverse), 0, levels);
            float error = values[i] - (q * scale + low);
            sum += error * error;
        }
        return MathF.Sqrt(sum);
    }

    private static InvalidDataException Invalid() =>
        new("The quantization search requires a finite, bounded FP32 prefix and a representable step.");
}
