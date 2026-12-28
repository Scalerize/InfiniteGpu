using static InfiniteGPU.Compute.Operators.MatrixFunction;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    private sealed partial class MatrixKernel
    {
        // In-place LAPACK layout: R in the upper triangle, unit Householder vectors underneath.
        private void Orthogonal(int batch, ReadOnlyMemory<byte>[] data, Span<byte> result)
        {
            var a = _a.Span;
            var tau = _tau.Span;
            int count = _k;
            if (_op.Function is HouseholderProduct or ApplyHouseholder)
            {
                count = data[1].Length / sizeof(float) / _batch;
                Load(data[1], batch, tau, 1, count, false);
            }
            else
            {
                for (int j = 0; j < _k; ++j)
                {
                    _token.ThrowIfCancellationRequested();
                    double norm = 0;
                    for (int i = j + 1; i < _m; ++i) norm += a[i * _n + j] * a[i * _n + j];
                    if (norm == 0) continue;
                    double alpha = a[j * _n + j];
                    double beta = -Math.CopySign(Math.Sqrt(norm + alpha * alpha), alpha);
                    tau[j] = 1 - alpha / beta;
                    a[j * _n + j] = beta;
                    for (int i = j + 1; i < _m; ++i) a[i * _n + j] /= alpha - beta;
                    Reflect(a, a, tau[j], j, _n, j + 1);
                }
            }
            if (_op.Function == PackedQr)
            {
                Write(_op.Projection == 0 ? a : tau, result);
                return;
            }
            if (_op.Function == Qr && _op.Projection == 1)
            {
                for (int i = 0; i < _m; ++i) a.Slice(i * _n, Math.Min(_n, i)).Clear();
                Write(a, result);
                return;
            }
            bool apply = _op.Function == ApplyHouseholder;
            int width = apply ? _w : result.Length / sizeof(float) / _m;
            var q = _b.Span;
            if (!apply) Identity(q, _m, width);
            for (int step = 0; step < count; ++step)
            {
                _token.ThrowIfCancellationRequested();
                int j = _op.Transpose != _op.Right ? step : count - 1 - step;
                Reflect(a, q, tau[j], j, width, 0);
            }
            if (apply) WriteRhs(q, result);
            else Write(q, result);
        }

        private void Reflect(ReadOnlySpan<double> a, Span<double> target, double tau, int j, int width, int first)
        {
            if (tau == 0 || first == width) return;
            var scale = _z.Span[..(width - first)];
            target.Slice(j * width + first, scale.Length).CopyTo(scale);
            for (int row = j + 1; row < _m; ++row)
                Accumulate(scale, target.Slice(row * width + first, scale.Length), a[row * _n + j]);
            Accumulate(target.Slice(j * width + first, scale.Length), scale, -tau);
            for (int row = j + 1; row < _m; ++row)
                Accumulate(target.Slice(row * width + first, scale.Length), scale, -tau * a[row * _n + j]);
        }
    }
}
