using System.Numerics;
using System.Runtime.InteropServices;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    // Round one transposed tile at a time. The same tile is reused by each
    // activation row. Every SIMD lane accumulates a different output column in
    // ascending depth order, exactly as in the portable scalar fallback.
    internal static void HalfWeightProduct(MatrixLayout shape, ReadOnlyMemory<byte>[] data, Span<byte> destination,
        CancellationToken token, bool vectorize = true)
    {
        token.ThrowIfCancellationRequested();
        var input = MemoryMarshal.Cast<byte, float>(data[0].Span);
        var weights = MemoryMarshal.Cast<byte, float>(data[1].Span);
        var bias = data.Length == 3 ? MemoryMarshal.Cast<byte, float>(data[2].Span) : default;
        var output = MemoryMarshal.Cast<byte, float>(destination);
        int k = shape.Columns, n = shape.Width, tileSize = Math.Min(MatrixLayout.HalfTile, n);
        Span<float> transposed = new float[checked(k * tileSize)];
        int lanes = Vector<float>.Count;
        for (int first = 0; first < n; first += tileSize)
        {
            int length = Math.Min(n - first, tileSize);
            for (int depth = 0; depth < k; ++depth)
            {
                if ((depth & 255) == 0) token.ThrowIfCancellationRequested();
                for (int column = 0; column < length; ++column)
                {
                    float value = weights[(first + column) * k + depth];
                    if (!float.IsFinite(value)) throw Invalid();
                    transposed[depth * tileSize + column] = (float)(Half)Math.Clamp(value, -65504f, 65504f);
                }
            }

            for (int m = 0; m < shape.Rows; ++m)
            {
                var x = input.Slice(m * k, k);
                var y = output.Slice(m * n + first, length);
                int column = 0;
                if (vectorize && Vector.IsHardwareAccelerated)
                    for (; column <= length - lanes; column += lanes)
                    {
                        var sum = Vector<float>.Zero;
                        for (int i = 0; i < k; ++i)
                        {
                            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                            var w = new Vector<float>(transposed.Slice(i * tileSize + column, lanes));
                            sum = Vector.FusedMultiplyAdd(new(x[i]), w, sum);
                        }
                        if (!bias.IsEmpty) sum += new Vector<float>(bias.Slice(first + column, lanes));
                        sum.CopyTo(y[column..]);
                    }
                for (; column < length; ++column)
                {
                    float sum = 0f;
                    for (int i = 0; i < k; ++i)
                    {
                        if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                        sum = MathF.FusedMultiplyAdd(x[i], transposed[i * tileSize + column], sum);
                    }
                    y[column] = bias.IsEmpty ? sum : sum + bias[first + column];
                }
            }
        }
    }
}
