using System.Numerics;
using System.Runtime.InteropServices;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>Single-token CPU paths. Keep the tensor operations for training, other layouts and devices.</summary>
internal static class DecodeVectors
{
    private static bool Dense(Tensor x) =>
        x.is_cpu() && x.dtype == ScalarType.Float32 && x.is_contiguous();

    private static Span<Vector<float>> Blocks(Tensor x) => MemoryMarshal.Cast<byte, Vector<float>>(x.bytes);

    internal static bool TryAccumulate(Tensor output, Tensor result, Tensor scores, int rank)
    {
        if (is_grad_enabled() || !Vector.IsHardwareAccelerated || !Dense(output) || !Dense(result) ||
            !Dense(scores) || output.ndim != 2 || result.ndim != 2 || result.size(0) != 1 ||
            output.size(0) != 1 || output.size(1) != result.size(1) || output.size(1) != 2048 ||
            scores.ndim != 2 || scores.size(1) != 1 || (uint)rank >= scores.size(0)) return false;

        var weight = new Vector<float>(MemoryMarshal.Cast<byte, float>(scores.bytes)[rank]);
        var destination = Blocks(output);
        var source = Blocks(result);
        for (int i = 0; i < destination.Length; i++)
            destination[i] += source[i] * weight;
        return true;
    }

    internal static Tensor Injection(Tensor projection, int streams)
    {
        if (streams == 4 && !is_grad_enabled() && Dense(projection) && projection.numel() == 4)
        {
            // The caller owns this fresh projection. Both scale factors are powers of two.
            var values = MemoryMarshal.Cast<byte, float>(projection.bytes);
            for (int i = 0; i < values.Length; i++) values[i] *= 0.25f;
            projection.sigmoid_();
            for (int i = 0; i < values.Length; i++) values[i] *= 2f;
            return projection;
        }
        return projection.div_(streams).sigmoid().mul(2);
    }

    internal static Tensor Mix(Tensor factors, Tensor normalized, int streams, int hidden)
    {
        if (!is_grad_enabled() && Vector.IsHardwareAccelerated && streams == 4 && hidden == 2048 &&
            Dense(factors) && Dense(normalized) && factors.ndim == 2 && normalized.ndim == 2 &&
            factors.size(0) == 1 && normalized.size(0) == 1 && factors.size(1) == 4 * hidden &&
            normalized.size(1) == 4 * hidden)
        {
            var result = empty(1, hidden, dtype: ScalarType.Float32, device: CPU);
            var x = Blocks(normalized);
            var w = Blocks(factors);
            var y = Blocks(result);
            int n = y.Length;
            for (int i = 0; i < n; ++i)
            {
                var sum = x[i] * w[i] + x[n + i] * w[n + i];
                sum += x[2 * n + i] * w[2 * n + i];
                sum += x[3 * n + i] * w[3 * n + i];
                y[i] = sum * 0.25f;
            }
            return result;
        }
        return (factors * normalized).view(-1, streams, hidden).mean([1]);
    }
}
