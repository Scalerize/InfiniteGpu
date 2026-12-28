using static InfiniteGPU.Compute.Operators.MatrixFunction;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    private sealed partial class MatrixKernel
    {
        // Lower Bunch-Kaufman storage. Only the active trailing square is permuted.
        // A negative pair -(p+1), -(p+1) describes a 2x2 diagonal block.
        private int FactorLdl(Span<double> a)
        {
            const double alpha = 0.6403882032022076;
            int n = _n, info = 0;
            for (int i = 0; i < n; ++i)
                for (int j = 0; j < i; ++j) a[j * n + i] = a[i * n + j];
            for (int k = 0; k < n;)
            {
                _token.ThrowIfCancellationRequested();
                int imax = k;
                double max = 0, diagonal = Math.Abs(a[k * n + k]);
                for (int i = k + 1; i < n; ++i)
                {
                    double entry = Math.Abs(a[i * n + k]);
                    if (entry > max) { max = entry; imax = i; }
                }
                int p = k;
                bool pair = false;
                if (max == 0 && diagonal == 0)
                {
                    if (_op.CheckErrors) throw Invalid();
                    if (info == 0) info = k + 1;
                    _pivots[k] = k + 1;
                    ++k;
                    continue;
                }
                if (diagonal < alpha * max)
                {
                    double row = 0;
                    for (int j = k; j < n; ++j)
                        if (j != imax) row = Math.Max(row, Math.Abs(a[imax * n + j]));
                    if (diagonal < alpha * max * (max / row))
                    {
                        p = imax;
                        pair = Math.Abs(a[p * n + p]) < alpha * row;
                    }
                }
                int swap = pair ? k + 1 : k;
                if (swap != p)
                {
                    for (int i = k; i < n; ++i)
                        (a[swap * n + i], a[p * n + i]) = (a[p * n + i], a[swap * n + i]);
                    for (int i = k; i < n; ++i)
                        (a[i * n + swap], a[i * n + p]) = (a[i * n + p], a[i * n + swap]);
                }
                int next = swap + 1;
                double d = a[k * n + k], e = pair ? a[swap * n + k] : 0, g = pair ? a[swap * n + swap] : 1;
                double determinant = d * g - e * e;
                if (determinant == 0) throw Invalid();
                for (int i = next; i < n; ++i)
                {
                    double x = a[i * n + k], y = pair ? a[i * n + swap] : 0;
                    a[i * n + k] = (g * x - e * y) / determinant;
                    if (pair) a[i * n + swap] = (d * y - e * x) / determinant;
                }
                for (int i = next; i < n; ++i)
                {
                    var target = a.Slice(i * n + next, n - next);
                    Accumulate(target, a.Slice(k * n + next, n - next), -a[i * n + k]);
                    if (pair) Accumulate(target, a.Slice(swap * n + next, n - next), -a[i * n + swap]);
                }
                _pivots[k] = pair ? -(p + 1) : p + 1;
                if (pair) _pivots[swap] = _pivots[k];
                k = next;
            }
            for (int i = 0; i < n; ++i) a.Slice(i * n + i + 1, n - i - 1).Clear();
            return info;
        }

        private void SolveLdl(ReadOnlySpan<double> a, Span<double> b)
        {
            for (int i = 0; i < _n;)
            {
                _token.ThrowIfCancellationRequested();
                bool pair = _pivots[i] < 0;
                int last = i + (pair ? 1 : 0);
                if (last >= _n || _pivots[i] != _pivots[last] || Math.Abs((long)_pivots[i]) <= last ||
                    Math.Abs((long)_pivots[i]) > _n) throw Invalid();
                Swap(b, _w, last, Math.Abs(_pivots[i]) - 1);
                for (int j = last + 1; j < _n; ++j)
                    for (int p = i; p <= last; ++p)
                        Accumulate(b.Slice(j * _w, _w), b.Slice(p * _w, _w), -a[j * _n + p]);
                double d = a[i * _n + i], e = pair ? a[last * _n + i] : 0, g = pair ? a[last * _n + last] : 1;
                double determinant = d * g - e * e;
                if (determinant == 0) throw Invalid();
                for (int k = 0; k < _w; ++k)
                {
                    double x = b[i * _w + k], y = pair ? b[last * _w + k] : 0;
                    b[i * _w + k] = (g * x - e * y) / determinant;
                    if (pair) b[last * _w + k] = (d * y - e * x) / determinant;
                }
                i = last + 1;
            }
            for (int last = _n - 1; last >= 0;)
            {
                _token.ThrowIfCancellationRequested();
                int i = last - (_pivots[last] < 0 ? 1 : 0);
                for (int j = last + 1; j < _n; ++j)
                    for (int p = i; p <= last; ++p)
                        Accumulate(b.Slice(p * _w, _w), b.Slice(j * _w, _w), -a[j * _n + p]);
                Swap(b, _w, last, Math.Abs(_pivots[last]) - 1);
                last = i - 1;
            }
        }
    }
}
