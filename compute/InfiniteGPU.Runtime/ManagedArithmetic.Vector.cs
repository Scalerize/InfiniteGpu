using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedArithmetic
{
    // Equivalent to Close, including same-signed infinities and the explicit
    // finite-difference guard when the tolerance overflows to infinity.
    private static int CloseBytes(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<byte> result,
        SpecialArithmetic op, CancellationToken token)
    {
        int i = 0, n = Vector<float>.Count;
        var absolute = new Vector<float>(op.AbsoluteTolerance);
        var relative = new Vector<float>(op.RelativeTolerance);
        for (; i <= result.Length - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            var lo = Vector.Narrow(CloseBlock(a, b, i, absolute, relative, op.EqualNaN),
                CloseBlock(a, b, i + n, absolute, relative, op.EqualNaN));
            var hi = Vector.Narrow(CloseBlock(a, b, i + 2 * n, absolute, relative, op.EqualNaN),
                CloseBlock(a, b, i + 3 * n, absolute, relative, op.EqualNaN));
            Vector.Narrow(lo, hi).CopyTo(result[i..]);
        }
        return i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<uint> CloseBlock(ReadOnlySpan<float> a, ReadOnlySpan<float> b, int i,
        Vector<float> absolute, Vector<float> relative, bool equalNaN)
    {
        var x = new Vector<float>(a[i..]);
        var y = b.Length == 1 ? new Vector<float>(b[0]) : new Vector<float>(b[i..]);
        var d = Vector.Abs(x - y);
        var close = Vector.Equals(x, y) | (Vector.LessThanOrEqual(d, new Vector<float>(float.MaxValue)) &
            Vector.LessThanOrEqual(d, absolute + relative * Vector.Abs(y)));
        if (equalNaN) close |= ~(Vector.Equals(x, x) | Vector.Equals(y, y));
        return Vector.AsVectorUInt32(close) & Vector<uint>.One;
    }

    private static int LogitBackward(ReadOnlySpan<float> gradient, ReadOnlySpan<float> x,
        Span<float> dst, float epsilon, CancellationToken token)
    {
        var low = new Vector<float>(epsilon < 0 ? 0f : epsilon);
        var high = new Vector<float>(epsilon < 0 ? 1f : 1f - epsilon);
        var rejected = new Vector<float>(epsilon < 0 ? float.NaN : 0f);
        int i = 0;
        for (; i <= dst.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            var value = new Vector<float>(x[i..]);
            var outside = Vector.LessThan(value, low) | Vector.GreaterThan(value, high);
            var slope = new Vector<float>(gradient[i..]) / (value * (Vector<float>.One - value));
            Vector.ConditionalSelect(outside, rejected, slope).CopyTo(dst[i..]);
        }
        return i;
    }

    // One byte mask covers exactly four FP32 vectors. Keep the two
    // multiplications separate so subnormal values and zero signs round as in ATen.
    private static void ScaleByMask(ReadOnlySpan<float> input, ReadOnlySpan<byte> mask,
        float scale, Span<float> output, CancellationToken token)
    {
        int i = 0;
        if (Avx512F.IsSupported && input.Length >= 16)
        {
            var multiplier = Vector512.Create(scale);
            for (; i <= input.Length - 16; i += 16)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                var lanes = Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(input), (nuint)i);
                var bits = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(mask), (nuint)i);
                var factors = Vector512.ConvertToSingle(Avx512F.ConvertToVector512Int32(bits));
                (lanes * factors * multiplier).StoreUnsafe(ref MemoryMarshal.GetReference(output), (nuint)i);
            }
        }
        else if (Vector.IsHardwareAccelerated)
        {
            var multiplier = new Vector<float>(scale);
            int lanes = Vector<float>.Count;
            for (; i <= input.Length - Vector<byte>.Count; i += Vector<byte>.Count)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                Vector.Widen(new Vector<byte>(mask[i..]), out var low, out var high);
                Vector.Widen(low, out var a, out var b);
                Vector.Widen(high, out var c, out var d);
                Scale(input, a, multiplier, output, i);
                Scale(input, b, multiplier, output, i + lanes);
                Scale(input, c, multiplier, output, i + 2 * lanes);
                Scale(input, d, multiplier, output, i + 3 * lanes);
            }
        }
        for (; i < input.Length; ++i)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            output[i] = input[i] * mask[i] * scale;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Scale(ReadOnlySpan<float> input, Vector<uint> bytes, Vector<float> multiplier, Span<float> output, int offset)
            => (new Vector<float>(input[offset..]) * Vector.ConvertToSingle(Vector.AsVectorInt32(bytes)) * multiplier).CopyTo(output[offset..]);
    }

    private static int SignBits(ReadOnlySpan<float> x, Span<byte> bits, CancellationToken token)
    {
        int i = 0, n = Vector<float>.Count;
        for (; i <= x.Length - Vector<byte>.Count; i += Vector<byte>.Count)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            var low = Vector.Narrow(Sign(x, i), Sign(x, i + n));
            var high = Vector.Narrow(Sign(x, i + 2 * n), Sign(x, i + 3 * n));
            Vector.Narrow(low, high).CopyTo(bits[i..]);
        }
        return i;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector<uint> Sign(ReadOnlySpan<float> input, int i) =>
            Vector.AsVectorUInt32(new Vector<float>(input[i..])) >>> 31;
    }

    // The reduced dimensions precede a contiguous suffix. Each lane accumulates
    // rows in original order, without a horizontal reduction or a temporary table.
    private static void SumLeading(ReadOnlySpan<float> input, Span<float> result, CancellationToken token)
    {
        if (result.Length == 1)
        {
            float sum = 0;
            for (int i = 0; i < input.Length; ++i)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                sum += input[i];
            }
            result[0] = sum;
            return;
        }
        const int block = 16384;
        for (int row = 0; row < input.Length; row += result.Length)
        for (int i = 0; i < result.Length; i += block)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(block, result.Length - i);
            var dst = result.Slice(i, size);
            TensorPrimitives.Add<float>(dst, input.Slice(row + i, size), dst);
        }
    }

    private static void FirstDifference(ReadOnlySpan<float> input, Span<float> result,
        int length, int inner, CancellationToken token)
    {
        int sourceStride = checked(length * inner);
        int targetStride = sourceStride - inner;
        const int block = 16384;
        for (int source = 0, target = 0; source < input.Length; source += sourceStride, target += targetStride)
        for (int i = 0; i < targetStride; i += block)
        {
            token.ThrowIfCancellationRequested();
            int size = Math.Min(block, targetStride - i);
            TensorPrimitives.Subtract<float>(input.Slice(source + i + inner, size),
                input.Slice(source + i, size), result.Slice(target + i, size));
        }
    }
}
