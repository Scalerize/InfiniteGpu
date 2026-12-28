using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    // One contiguous row of B feeds four int32 accumulators at a time. Both
    // widening steps preserve signedness. Accumulation wraps like ATen _int_mm.
    private static void IntegerRow(sbyte scalar, ReadOnlySpan<sbyte> row, Span<int> output, CancellationToken token)
    {
        int k = 0;
        if (Vector512.IsHardwareAccelerated && row.Length >= Vector512<sbyte>.Count)
        {
            var factor = Vector512.Create((int)scalar);
            var x = MemoryMarshal.Cast<sbyte, Vector512<sbyte>>(row);
            var y = MemoryMarshal.Cast<int, Vector512<int>>(output);
            for (int i = 0; i < x.Length; ++i)
            {
                if ((i & 63) == 0) token.ThrowIfCancellationRequested();
                var (low, high) = Vector512.Widen(x[i]);
                var (a, b) = Vector512.Widen(low);
                var (c, d) = Vector512.Widen(high);
                int start = 4 * i;
                y[start] += a * factor;
                y[start + 1] += b * factor;
                y[start + 2] += c * factor;
                y[start + 3] += d * factor;
            }
            k = x.Length * Vector512<sbyte>.Count;
        }
        if (Vector.IsHardwareAccelerated && row.Length - k >= Vector<sbyte>.Count)
        {
            var factor = new Vector<int>(scalar);
            var x = MemoryMarshal.Cast<sbyte, Vector<sbyte>>(row[k..]);
            var y = MemoryMarshal.Cast<int, Vector<int>>(output[k..]);
            for (int i = 0; i < x.Length; ++i)
            {
                if ((i & 127) == 0) token.ThrowIfCancellationRequested();
                Vector.Widen(x[i], out var low, out var high);
                Vector.Widen(low, out var a, out var b);
                Vector.Widen(high, out var c, out var d);
                int start = 4 * i;
                y[start] += a * factor;
                y[start + 1] += b * factor;
                y[start + 2] += c * factor;
                y[start + 3] += d * factor;
            }
            k += x.Length * Vector<sbyte>.Count;
        }
        for (; k < row.Length; ++k)
        {
            if ((k & 4095) == 0) token.ThrowIfCancellationRequested();
            output[k] = unchecked(output[k] + scalar * row[k]);
        }
    }
}
