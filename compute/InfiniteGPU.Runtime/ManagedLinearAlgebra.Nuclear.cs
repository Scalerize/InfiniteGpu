using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using CommunityToolkit.HighPerformance;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    private sealed partial class MatrixKernel
    {
        internal static void Nuclear(MatrixNormLayout layout, TensorSpec input, ReadOnlySpan<byte> source,
            Span<byte> destination, CancellationToken token)
        {
            var data = MemoryMarshal.Cast<byte, float>(source);
            var results = MemoryMarshal.Cast<byte, float>(destination);
            var axes = input.Dimensions.AsSpan();
            int small = layout.Axis, large = layout.ColumnAxis;
            if (axes[small] > axes[large] || axes[small] == axes[large] && small > large)
                (small, large) = (large, small);
            int k = (int)axes[small], width = (int)axes[large];
            int rowStride = 1, laneStride = 1;
            for (int d = axes.Length - 1; d >= 0; --d)
            {
                if (d > small) rowStride *= (int)axes[d];
                if (d > large) laneStride *= (int)axes[d];
            }

            // Store each Jacobi column as one contiguous row. Only a single
            // matrix lives here, irrespective of how many batch axes precede it.
            var scratch = new double[k * width];
            var columns = new Span2D<double>(scratch, k, width);
            const int tile = 4096;
            for (int batch = 0; batch < results.Length; ++batch)
            {
                token.ThrowIfCancellationRequested();
                int origin = 0, stride = 1, index = batch;
                for (int d = axes.Length - 1; d >= 0; --d)
                {
                    if (d != small && d != large)
                    {
                        origin += index % (int)axes[d] * stride;
                        index /= (int)axes[d];
                    }
                    stride *= (int)axes[d];
                }
                for (int i = 0; i < k; ++i)
                {
                    var column = columns.GetRowSpan(i);
                    int start = origin + i * rowStride;
                    for (int at = 0; at < width; at += tile)
                    {
                        token.ThrowIfCancellationRequested();
                        int count = Math.Min(tile, width - at);
                        if (laneStride == 1)
                        {
                            var part = data.Slice(start + at, count);
                            if (!TensorPrimitives.IsFiniteAll(part)) throw Invalid();
                            TensorPrimitives.ConvertChecked<float, double>(part, column.Slice(at, count));
                        }
                        else for (int j = at; j < at + count; ++j)
                        {
                            float value = data[start + j * laneStride];
                            if (!float.IsFinite(value)) throw Invalid();
                            column[j] = value;
                        }
                    }
                }
                Jacobi(scratch, default, width, k, false, token);
                double total = 0;
                for (int i = 0; i < k; ++i)
                {
                    var column = columns.GetRowSpan(i);
                    double sum = 0;
                    for (int at = 0; at < width; at += tile)
                    {
                        token.ThrowIfCancellationRequested();
                        sum += TensorPrimitives.SumOfSquares<double>(column.Slice(at, Math.Min(tile, width - at)));
                    }
                    total += Math.Sqrt(sum);
                }
                results[batch] = (float)total;
            }
        }

        // A single traversal of a column pair gives both squared norms and
        // their dot product. The receiver uses FP64 even for FP32 inputs.
        private static (double, double, double) PackedProducts(ReadOnlySpan<double> a, ReadOnlySpan<double> b,
            CancellationToken token)
        {
            double xx = 0, yy = 0, xy = 0;
            int i = 0;
            if (Vector512.IsHardwareAccelerated && a.Length >= Vector512<double>.Count)
            {
                var ax = Vector512<double>.Zero;
                var by = ax;
                var ab = ax;
                for (; i <= a.Length - Vector512<double>.Count; i += Vector512<double>.Count)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    var x = Vector512.Create<double>(a[i..]);
                    var y = Vector512.Create<double>(b[i..]);
                    ax += x * x;
                    by += y * y;
                    ab += x * y;
                }
                xx = Vector512.Sum(ax);
                yy = Vector512.Sum(by);
                xy = Vector512.Sum(ab);
            }
            if (Vector.IsHardwareAccelerated && a.Length - i >= Vector<double>.Count)
            {
                var ax = Vector<double>.Zero;
                var by = ax;
                var ab = ax;
                for (; i <= a.Length - Vector<double>.Count; i += Vector<double>.Count)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    var x = new Vector<double>(a[i..]);
                    var y = new Vector<double>(b[i..]);
                    ax += x * x;
                    by += y * y;
                    ab += x * y;
                }
                xx += Vector.Sum(ax);
                yy += Vector.Sum(by);
                xy += Vector.Sum(ab);
            }
            for (; i < a.Length; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                xx += a[i] * a[i];
                yy += b[i] * b[i];
                xy += a[i] * b[i];
            }
            return (xx, yy, xy);
        }

        private static void RotatePacked(Span<double> a, Span<double> b, double c, double s, CancellationToken token)
        {
            int i = 0;
            if (Vector512.IsHardwareAccelerated)
                for (; i <= a.Length - Vector512<double>.Count; i += Vector512<double>.Count)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    var x = Vector512.Create<double>(a[i..]);
                    var y = Vector512.Create<double>(b[i..]);
                    (x * c - y * s).CopyTo(a[i..]);
                    (x * s + y * c).CopyTo(b[i..]);
                }
            if (Vector.IsHardwareAccelerated)
                for (; i <= a.Length - Vector<double>.Count; i += Vector<double>.Count)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    var x = new Vector<double>(a[i..]);
                    var y = new Vector<double>(b[i..]);
                    (x * c - y * s).CopyTo(a[i..]);
                    (x * s + y * c).CopyTo(b[i..]);
                }
            for (; i < a.Length; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                double x = a[i], y = b[i];
                a[i] = c * x - s * y;
                b[i] = s * x + c * y;
            }
        }
    }
}
