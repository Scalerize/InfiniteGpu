using System;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Both logical rows and column cuts must use the same physical
/// channel axis for the scale and the zero point. A scalar is replicated.</summary>
internal static class WeightQuantization
{
    internal static bool TryAxis(bool convolution, long[] weights, long[] scales, long[] centers, out int axis)
    {
        axis = -1;
        if ((scales is [] or [1]) && (centers is [] or [1])) return true;
        if (weights.Length < 2 || !scales.AsSpan().SequenceEqual(centers)) return false;

        if (convolution || weights.Length == 2 && scales.Length == 1)
        {
            axis = 0;
            return scales is [var width] && width == (convolution ? weights[0] : weights[1]);
        }
        // [..., K, N] is paired with [..., 1, N]. No parameter may vary
        // inside a dot product or broadcast over an unverified batch.
        axis = weights.Length - 1;
        return scales.Length == weights.Length && scales[^2] == 1 && scales[^1] == weights[^1] &&
            scales.AsSpan()[..^2].SequenceEqual(weights.AsSpan()[..^2]);
    }
}
