using System.Numerics.Tensors;
using static InfiniteGPU.Compute.Operators.MatrixFunction;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    private sealed partial class MatrixKernel
    {
        private int FactorCholesky(Span<double> a)
        {
            if (_op.Upper) Transpose(a);
            int info = 0;
            for (int i = 0; i < _m; ++i)
            {
                _token.ThrowIfCancellationRequested();
                for (int j = 0; j <= i; ++j)
                {
                    double value = a[i * _n + j];
                    for (int r = 0; r < j; ++r) value -= a[i * _n + r] * a[j * _n + r];
                    if (i == j && !(value > 0))
                    {
                        if (_op.CheckErrors) throw Invalid();
                        info = i + 1;
                        a[i * _n + i] = value;
                        break;
                    }
                    a[i * _n + j] = i == j ? Math.Sqrt(value) : value / a[j * _n + j];
                }
                if (info != 0) break;
            }
            for (int i = 0; i < _m; ++i) a.Slice(i * _n + i + 1, _n - i - 1).Clear();
            if (_op.Upper) Transpose(a);
            return info;
        }

        private void Transpose(Span<double> a)
        {
            for (int i = 0; i < _n; ++i)
                for (int j = 0; j < i; ++j)
                    (a[i * _n + j], a[j * _n + i]) = (a[j * _n + i], a[i * _n + j]);
        }

        private int FactorLu(Span<double> a)
        {
            int info = 0;
            for (int i = 0; i < _k; ++i)
            {
                _token.ThrowIfCancellationRequested();
                int max = i;
                for (int row = i + 1; row < _m; ++row)
                    if (Math.Abs(a[row * _n + i]) > Math.Abs(a[max * _n + i])) max = row;
                _pivots[i] = max + 1;
                Swap(a, _n, max, i);
                double diagonal = a[i * _n + i];
                if (diagonal == 0)
                {
                    if (_op.CheckErrors) throw Invalid();
                    if (info == 0) info = i + 1;
                    continue;
                }
                var pivot = a.Slice(i * _n + i + 1, _n - i - 1);
                for (int r = i + 1; r < _m; ++r)
                {
                    double factor = a[r * _n + i] /= diagonal;
                    Accumulate(a.Slice(r * _n + i + 1, pivot.Length), pivot, -factor);
                }
            }
            return info;
        }

        private static void Swap(Span<double> values, int width, int a, int b)
        {
            if (a == b) return;
            for (int j = 0; j < width; ++j)
                (values[a * width + j], values[b * width + j]) = (values[b * width + j], values[a * width + j]);
        }

        private void SolveLu(ReadOnlySpan<double> a, Span<double> b, int width, bool transpose)
        {
            if (!transpose)
            {
                for (int i = 0; i < _n; ++i) Swap(b, width, i, _pivots[i] - 1);
                Triangular(a, b, width, false, false, true);
                Triangular(a, b, width, true, false, false);
            }
            else
            {
                Triangular(a, b, width, true, true, false);
                Triangular(a, b, width, false, true, true);
                for (int i = _n - 1; i >= 0; --i) Swap(b, width, i, _pivots[i] - 1);
            }
        }

        private void Triangular(ReadOnlySpan<double> a, Span<double> b, int width, bool upper, bool transpose, bool unit)
        {
            bool reverse = upper != transpose;
            for (int k = 0; k < _n; ++k)
            {
                _token.ThrowIfCancellationRequested();
                int i = reverse ? _n - k - 1 : k;
                var target = b.Slice(i * width, width);
                for (int c = 0; c < k; ++c)
                {
                    int j = reverse ? _n - c - 1 : c;
                    double entry = a[transpose ? j * _n + i : i * _n + j];
                    Accumulate(target, b.Slice(j * width, width), -entry);
                }
                if (!unit)
                    for (int j = 0; j < width; ++j) target[j] /= a[i * _n + i];
            }
        }

        private void Unpack(ReadOnlySpan<double> a, Span<double> x)
        {
            switch (_op.Projection)
            {
                case 0:
                    Identity(x, _m, _m);
                    for (int i = _k - 1; i >= 0; --i) Swap(x, _m, i, _pivots[i] - 1);
                    break;
                case 1:
                    for (int i = 0; i < _m; ++i)
                        for (int j = 0; j < _k && j <= i; ++j) x[i * _k + j] = i == j ? 1 : a[i * _n + j];
                    break;
                case 2:
                    for (int i = 0; i < _k; ++i) a.Slice(i * _n + i, _n - i).CopyTo(x[(i * _n + i)..]);
                    break;
            }
        }

        // Scaling and squaring. At ||A||∞ <= 1/2 the remainder of degree 18
        // is smaller than double precision rounding error.
        private void Exp(Span<double> a, Span<double> term, Span<double> sum, Span<double> product)
        {
            double norm = 0;
            for (int i = 0; i < _n; ++i)
            {
                double row = 0;
                for (int j = 0; j < _n; ++j) row += Math.Abs(a[i * _n + j]);
                norm = Math.Max(norm, row);
            }
            int squares = norm <= .5 ? 0 : (int)Math.Ceiling(Math.Log2(2 * norm));
            // Differentiate the same scaled Taylor series and each squaring.
            // For real inputs the adjoint is the Fréchet derivative at Aᵀ.
            // Only three extra n² slots are needed alongside the source gradient.
            double scale = Math.ScaleB(1, -squares);
            TensorPrimitives.Multiply<double>(a, scale, a);
            bool gradient = !_tangent.IsEmpty;
            int n = a.Length;
            var dTerm = gradient ? _tangent.Span[..n] : default;
            var dSum = gradient ? _tangent.Span.Slice(n, n) : default;
            var dProduct = gradient ? _tangent.Span[(2 * n)..] : default;
            if (gradient)
            {
                TensorPrimitives.Multiply<double>(_z.Span, scale, _z.Span);
                dTerm.Clear();
                dSum.Clear();
            }
            Identity(term, _n, _n);
            Identity(sum, _n, _n);
            for (int i = 1; i <= 18; ++i)
            {
                if (gradient)
                {
                    Multiply(dTerm, a, dProduct);
                    Multiply(term, _z.Span, dProduct, add: true);
                    TensorPrimitives.Divide<double>(dProduct, i, dTerm);
                    TensorPrimitives.Add<double>(dTerm, dSum, dSum);
                }
                Multiply(term, a, product);
                TensorPrimitives.Divide<double>(product, i, term);
                TensorPrimitives.Add<double>(term, sum, sum);
            }
            for (int i = 0; i < squares; ++i)
            {
                if (gradient)
                {
                    Multiply(dSum, sum, dProduct);
                    Multiply(sum, dSum, dProduct, add: true);
                    dProduct.CopyTo(dSum);
                }
                Multiply(sum, sum, product);
                product.CopyTo(sum);
            }
        }

        private void Multiply(ReadOnlySpan<double> a, ReadOnlySpan<double> b, Span<double> result, bool add = false)
        {
            if (!add) result.Clear();
            for (int i = 0; i < _n; ++i)
            {
                _token.ThrowIfCancellationRequested();
                var row = result.Slice(i * _n, _n);
                for (int k = 0; k < _n; ++k) Accumulate(row, b.Slice(k * _n, _n), a[i * _n + k]);
            }
        }
    }
}
