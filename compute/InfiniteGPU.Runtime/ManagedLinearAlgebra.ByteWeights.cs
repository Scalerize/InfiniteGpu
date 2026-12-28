using CommunityToolkit.HighPerformance;
using System.Runtime.InteropServices;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    internal static void ByteWeightProduct(MatrixLayout shape, ReadOnlyMemory<byte>[] data, Span<byte> destination,
        CancellationToken token, bool vectorize = true)
    {
        token.ThrowIfCancellationRequested();
        var input = MemoryMarshal.Cast<byte, float>(data[0].Span);
        var weights = MemoryMarshal.Cast<byte, sbyte>(data[1].Span);
        var offsets = MemoryMarshal.Cast<byte, int>(data[2].Span);
        var bias = MemoryMarshal.Cast<byte, float>(data[3].Span);
        var weightsScale = BitConverter.ToSingle(data[4].Span);
        var weightsZero = BitConverter.ToInt32(data[5].Span);
        var quantizedWeights = new AffineParameters(weightsScale, weightsZero, true);
        var (min, max) = AffineParameters.Extrema(input, token);
        var (scale, zero) = AffineParameters.Range(min, max, 0, 255, false, packedActivation: true);
        var activation = new AffineParameters(scale, zero, false);
        ByteProduct(shape, input, weights, bias, offsets, activation, quantizedWeights, null, destination, token, vectorize);
    }

    internal static void WrappedWeightProduct(MatrixLayout shape, ReadOnlyMemory<byte>[] data, Span<byte> destination,
        CancellationToken token, bool vectorize = true)
    {
        token.ThrowIfCancellationRequested();
        AffineParameters Read(int slot, bool signed) =>
            new(BitConverter.ToSingle(data[slot].Span), BitConverter.ToInt64(data[slot + 1].Span), signed);
        var activation = Read(1, false);
        var parameters = Read(4, true);
        var output = Read(7, false);
        byte[] codes = new byte[checked(shape.Columns * shape.Width)];
        QuantizedKernel.Encode(parameters, MemoryMarshal.Cast<byte, float>(data[3].Span), codes, token);
        ByteProduct(shape, MemoryMarshal.Cast<byte, float>(data[0].Span), MemoryMarshal.Cast<byte, sbyte>(codes.AsSpan()),
            MemoryMarshal.Cast<byte, float>(data[6].Span), [], activation, parameters, output, destination, token, vectorize);
    }

    internal static void ValidateByteColumns(int k, ReadOnlySpan<sbyte> weights, ReadOnlySpan<float> bias,
        ReadOnlySpan<int> offsets, int weightsZero, CancellationToken token, bool vectorize = true,
        Span<int> generated = default)
    {
        for (int c = 0; c < bias.Length; ++c)
        {
            token.ThrowIfCancellationRequested();
            int offset = -weightsZero * k;
            // Some packers sum pairs of unsigned-byte * signed-byte products in
            // saturating 16-bit lanes. Prove safety even if the packing order
            // changes by considering the two largest contributions of either sign.
            var row = weights.Slice(c * k, k);
            if (vectorize && k >= 16 && !row.ContainsAnyExceptInRange((sbyte)-64, (sbyte)64))
                offset += ByteReduction.Sum(row.Cast<sbyte, byte>(), signed: true, token);
            else
            {
                int low = 0, high = 0;
                foreach (int value in row)
                {
                    if (high + value > 128 || low + value < -128) throw Invalid();
                    low = Math.Min(low, value);
                    high = Math.Max(high, value);
                    offset += value;
                }
            }
            if (!offsets.IsEmpty && offset != offsets[c] || !float.IsFinite(bias[c])) throw Invalid();
            if (!generated.IsEmpty) generated[c] = offset;
        }
    }

    private static void ByteProduct(MatrixLayout shape, ReadOnlySpan<float> input, ReadOnlySpan<sbyte> weights,
        ReadOnlySpan<float> bias, ReadOnlySpan<int> offsets, AffineParameters activation, AffineParameters quantizedWeights,
        AffineParameters? requantization, Span<byte> destination, CancellationToken token, bool vectorize)
    {
        var output = MemoryMarshal.Cast<byte, float>(destination);
        int k = shape.Columns, n = shape.Width, zero = activation.ZeroPoint, weightsZero = quantizedWeights.ZeroPoint;
        // Dynamic packs supply checked offsets. Wrapped packs need them once
        // per output channel so zero points stay outside the hot inner loop.
        Span<int> generated = offsets.IsEmpty ? new int[n] : default;
        ValidateByteColumns(k, weights, bias, offsets, weightsZero, token, vectorize, generated);
        ReadOnlySpan<int> columns = offsets.IsEmpty ? generated : offsets;

        float multiplier = (float)activation.Scale * (float)quantizedWeights.Scale;
        if (!float.IsNormal(multiplier)) throw Invalid();
        float outputScale = (float)(requantization?.Scale ?? 1);
        float outputMultiplier = multiplier / outputScale;
        if (!float.IsNormal(outputMultiplier)) throw Invalid();
        Span<byte> row = GC.AllocateUninitializedArray<byte>(k);
        for (int r = 0; r < shape.Rows; ++r)
        {
            token.ThrowIfCancellationRequested();
            var source = input.Slice(r * k, k);
            if (vectorize) QuantizedKernel.Encode(activation, source, row, token);
            else
                for (int i = 0; i < k; ++i)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    row[i] = activation.Quantize(source[i]);
                }

            int correction = vectorize && weightsZero != 0
                ? ByteReduction.Sum(row, signed: false, token) * weightsZero : 0;
            for (int c = 0; c < n; ++c)
            {
                token.ThrowIfCancellationRequested();
                var codes = weights.Slice(c * k, k);
                int centered = 0;
                if (vectorize)
                {
                    int offset = columns[c];
                    int dot = ByteDot(row, codes, offset + k * weightsZero);
                    centered = checked(dot - correction - zero * offset);
                }
                else
                    for (int i = 0; i < k; ++i)
                        centered += (row[i] - zero) * (codes[i] - weightsZero);
                float value;
                if (requantization is { } target)
                {
                    // Scalar tails divide bias by sx*sw, vector paths multiply by its
                    // reciprocal. Admit only a rounding bin common to both paths.
                    float divide = (centered + bias[c] / multiplier) * outputMultiplier;
                    float scaled = (centered + bias[c] * (1f / multiplier)) * outputMultiplier;
                    if (!float.IsFinite(divide) || !float.IsFinite(scaled) ||
                        MathF.Max(MathF.Abs(divide), MathF.Abs(scaled)) >= int.MaxValue) throw Invalid();
                    float code = Math.Clamp(MathF.Round(divide) + target.ZeroPoint, 0, 255);
                    if (code != Math.Clamp(MathF.Round(scaled) + target.ZeroPoint, 0, 255)) throw Invalid();
                    value = (code - target.ZeroPoint) * outputScale;
                }
                else value = centered * multiplier + bias[c];
                if (!float.IsFinite(value)) throw Invalid();
                output[r * n + c] = value;
            }
        }
    }
}
