using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    // One compensated signed byte can range from -255 to 255. Interleave
    // neither the scratch nor the dot products: one plane per nibble.
    private static void DynamicProduct(MatrixLayout shape, int block, ReadOnlyMemory<byte>[] data,
        Span<byte> destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var input = MemoryMarshal.Cast<byte, float>(data[0].Span);
        var weights = data[1].Span;
        var scales = MemoryMarshal.Cast<byte, float>(data[2].Span);
        var bias = data.Length == 4 ? MemoryMarshal.Cast<byte, float>(data[3].Span) : default;
        var output = MemoryMarshal.Cast<byte, float>(destination);
        int k = shape.Columns, bytes = k / 2, groups = k / block;
        var scratch = new short[k];
        var even = scratch.AsSpan(0, bytes);
        var odd = scratch.AsSpan(bytes);
        for (int row = 0; row < shape.Rows; ++row)
        {
            var x = input.Slice(row * k, k);
            float step = QuantizeRow(x, even, odd, groups != 1, token);
            for (int column = 0; column < shape.Width; ++column)
            {
                if ((column & 127) == 0) token.ThrowIfCancellationRequested();
                float sum = 0;
                for (int group = 0; group < groups; ++group)
                {
                    int start = group * (block / 2);
                    var codes = weights.Slice(column * bytes + start, block / 2);
                    int dot = NibbleProduct(codes, even[start..], odd[start..], token);
                    float scale = scales[column * groups + group];
                    if (!(scale > 0) || !float.IsFinite(scale)) throw Invalid();
                    sum += dot * scale;
                }
                float result = sum * step;
                if (!bias.IsEmpty)
                {
                    if (!float.IsFinite(bias[column])) throw Invalid();
                    result += bias[column];
                }
                if (float.IsNaN(result)) throw Invalid();
                output[row * shape.Width + column] = Math.Clamp(result, float.MinValue, float.MaxValue);
            }
        }
    }

    private static float QuantizeRow(ReadOnlySpan<float> values, Span<short> even, Span<short> odd,
        bool grouped, CancellationToken token)
    {
        float low = 0, high = 0;
        for (int i = 0; i < values.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            float x = values[i];
            if (!float.IsFinite(x)) throw Invalid();
            low = MathF.Min(low, x);
            high = MathF.Max(high, x);
        }
        float factor = low == high ? 1f : byte.MaxValue / (high - low);
        if (!float.IsFinite(factor) || !(factor > 0)) throw Invalid();
        // Preserve the two FP32 addition orders used when choosing an anchor.
        // Ties in the zero point round to even. Data ties round away from zero.
        float minimum = low * factor, maximum = high * factor;
        float imbalance = grouped ? (sbyte.MinValue + minimum + sbyte.MaxValue) + maximum
            : (sbyte.MinValue + minimum) + (sbyte.MaxValue + maximum);
        float anchor = imbalance > 0 ? sbyte.MinValue - minimum : sbyte.MaxValue - maximum;
        int zero = (int)MathF.Round(Math.Clamp(anchor, sbyte.MinValue, sbyte.MaxValue));
        int lower = sbyte.MinValue - zero, upper = sbyte.MaxValue - zero;
        for (int pair = 0; pair < even.Length; ++pair)
        {
            if ((pair & 2047) == 0) token.ThrowIfCancellationRequested();
            even[pair] = Code(values[2 * pair]);
            odd[pair] = Code(values[2 * pair + 1]);
        }
        return 1f / factor;

        short Code(float x) => (short)Math.Clamp((int)MathF.Round(x * factor, MidpointRounding.AwayFromZero), lower, upper);
    }

    internal static int NibbleProduct(ReadOnlySpan<byte> pairs, ReadOnlySpan<short> even, ReadOnlySpan<short> odd,
        CancellationToken token, bool vectorize = true)
    {
        int position = 0, sum = 0;
        if (vectorize && Vector.IsHardwareAccelerated && pairs.Length >= Vector<byte>.Count)
        {
            var lanes = Vector<int>.Zero;
            var center = new Vector<byte>(8);
            var low = new Vector<byte>(15);
            for (; position <= pairs.Length - Vector<byte>.Count; position += Vector<byte>.Count)
            {
                if ((position & 2047) == 0) token.ThrowIfCancellationRequested();
                var pair = new Vector<byte>(pairs[position..]);
                lanes += BlockProduct(Vector.AsVectorSByte((pair & low) - center), even[position..]);
                lanes += BlockProduct(Vector.AsVectorSByte((pair >> 4) - center), odd[position..]);
            }
            sum = Vector.Sum(lanes);
        }
        for (; position < pairs.Length; ++position)
        {
            if ((position & 2047) == 0) token.ThrowIfCancellationRequested();
            byte packed = pairs[position];
            sum += even[position] * ((packed & 15) - 8) + odd[position] * ((packed >> 4) - 8);
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<int> BlockProduct(Vector<sbyte> codes, ReadOnlySpan<short> x)
    {
        Vector.Widen(codes, out var a, out var b);
        Vector.Widen(a * new Vector<short>(x), out var a0, out var a1);
        Vector.Widen(b * new Vector<short>(x[Vector<short>.Count..]), out var b0, out var b1);
        return a0 + a1 + b0 + b1;
    }
}
