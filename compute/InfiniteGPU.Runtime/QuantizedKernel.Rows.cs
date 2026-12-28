using CommunityToolkit.HighPerformance;

namespace InfiniteGPU.Runtime;

internal static partial class QuantizedKernel
{
    private static AffineParameters WeightRange(ReadOnlySpan<float> values, CancellationToken token)
    {
        var (min, max) = AffineParameters.Extrema(values, token);
        var (scale, zero) = AffineParameters.Range(min, max, -128, 127, false, packedActivation: true);
        return new((float)scale, zero, signed: true);
    }

    // One centered sum per row of the logical [N,K] weight.
    private static void CenteredRows(ReadOnlySpan<byte> raw, int zero, Span<byte> result, CancellationToken token)
    {
        var offsets = result.Cast<byte, int>();
        int width = raw.Length / offsets.Length;
        for (int row = 0; row < offsets.Length; ++row)
        {
            if ((row & 255) == 0) token.ThrowIfCancellationRequested();
            offsets[row] = ByteReduction.Sum(raw.Slice(row * width, width), signed: true, token) - width * zero;
        }
    }
}
