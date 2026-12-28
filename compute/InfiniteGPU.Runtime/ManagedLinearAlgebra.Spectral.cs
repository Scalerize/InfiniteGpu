using System.Numerics;
using System.Runtime.InteropServices;
using static InfiniteGPU.Compute.Operators.MatrixFunction;

namespace InfiniteGPU.Runtime;

internal static partial class ManagedLinearAlgebra
{
    private sealed partial class MatrixKernel
    {
        private void GeneralEigen(ReadOnlySpan<double> a, Span<byte> result)
        {
            var output = MemoryMarshal.Cast<byte, float>(result);
            output.Clear();
            if (_n == 1) { output[0] = _op.Projection == 0 ? (float)a[0] : 1; return; }
            double center = (a[0] + a[3]) / 2, delta = (a[0] - a[3]) / 2;
            double discriminant = delta * delta + a[1] * a[2];
            var root = Complex.Sqrt(discriminant);
            Complex first = center + root, second = center - root;
            if (a[1] == 0 || a[2] == 0) { first = a[0]; second = a[3]; }
            else if (discriminant > 0)
            {
                // Compute the smaller eigenvalue from the determinant to avoid cancellation.
                double large = center + Math.CopySign(root.Real, center);
                double small = (a[0] * a[3] - a[1] * a[2]) / large;
                first = large;
                second = small;
            }
            for (int j = 0; j < 2; ++j)
            {
                var lambda = j == 0 ? first : second;
                if (_op.Projection == 0)
                {
                    output[2 * j] = (float)lambda.Real;
                    output[2 * j + 1] = (float)lambda.Imaginary;
                    continue;
                }
                Complex x = a[1], y = lambda - a[0];
                if (double.Hypot((lambda - a[3]).Magnitude, a[2]) > double.Hypot(x.Magnitude, y.Magnitude))
                {
                    x = lambda - a[3];
                    y = a[2];
                }
                double length = double.Hypot(x.Magnitude, y.Magnitude);
                if (length == 0) { output[j * 6] = 1; continue; }
                var anchor = x.Magnitude >= y.Magnitude ? x : y;
                var scale = Complex.Conjugate(anchor) / anchor.Magnitude / length;
                x *= scale;
                y *= scale;
                output[2 * j] = (float)x.Real;
                output[2 * j + 1] = (float)x.Imaginary;
                output[4 + 2 * j] = (float)y.Real;
                output[5 + 2 * j] = (float)y.Imaginary;
            }
        }

        // One-sided Jacobi on the taller orientation avoids squaring the condition number.
        // For symmetric spectra, use two-sided rotations to retain the eigenvalue signs.
        private void Spectral(ReadOnlyMemory<byte>[] data, Span<byte> result, int batch)
        {
            var a = _a.Span;
            var right = _b.Span;
            var left = _x.Span;
            var values = _tau.Span;
            var y = _y.Span;
            int rows = Math.Max(_m, _n), k = _k;
            bool eigen = _op.Function == SymmetricEigen;
            if (eigen || _op.Hermitian)
            {
                for (int i = 0; i < _m; ++i)
                    for (int j = 0; j < i; ++j)
                    {
                        if (_op.Upper) a[i * k + j] = a[j * k + i];
                        else a[j * k + i] = a[i * k + j];
                    }
            }
            bool wide = _m < _n;
            if (wide)
            {
                for (int i = 0; i < rows; ++i)
                    for (int j = 0; j < k; ++j) y[i * k + j] = a[j * rows + i];
                y.CopyTo(a);
            }
            Identity(right, k, k);
            Jacobi(a, right, rows, k, eigen, _token);
            for (int i = 0; i < k; ++i)
                values[i] = eigen ? a[i * k + i] : Math.Sqrt(ColumnDot(a, rows, k, i, i));
            for (int i = 0; i < k; ++i)
            {
                int selected = i;
                for (int j = i + 1; j < k; ++j)
                    if (eigen ? values[j] < values[selected] : values[j] > values[selected]) selected = j;
                if (selected == i) continue;
                (values[i], values[selected]) = (values[selected], values[i]);
                SwapColumns(right, k, k, selected, i);
                if (!eigen) SwapColumns(a, rows, k, selected, i);
            }
            if (eigen)
            {
                Write(_op.Projection == 0 ? values : right, result);
                return;
            }
            if (_op.Function == LeastSquares)
            {
                // Drivers gelsd and gelss expose all four static ports for overdetermined
                // full-column-rank systems. A rank-deficient system has empty residuals.
                double cutoff = (_op.RelativeTolerance ?? _m * Math.ScaleB(1d, -23)) * values[0];
                if (values[k - 1] <= cutoff)
                    throw new NotSupportedException("Rank-deficient least squares would require an empty residual port.");
                if (_op.Projection == 3) { Write(values, result); return; }
                if (_op.Projection == 2)
                {
                    long rank = k;
                    MemoryMarshal.Write(result, in rank);
                    return;
                }
                var source = MemoryMarshal.Cast<byte, float>(data[0].Span).Slice(batch * _m * k, _m * k);
                var rhs = MemoryMarshal.Cast<byte, float>(data[1].Span).Slice(batch * _m * _w, _m * _w);
                var buffer = _z.Span[.._w];
                for (int s = 0; s < k; ++s)
                {
                    _token.ThrowIfCancellationRequested();
                    buffer.Clear();
                    for (int row = 0; row < _m; ++row)
                        for (int j = 0; j < _w; ++j)
                            buffer[j] += a[row * k + s] * rhs[row * _w + j];
                    for (int i = 0; i < k; ++i)
                        Accumulate(y.Slice(i * _w, _w), buffer, right[i * k + s] / (values[s] * values[s]));
                }
                if (_op.Projection == 0) { Write(y, result); return; }
                for (int row = 0; row < _m; ++row)
                {
                    _token.ThrowIfCancellationRequested();
                    for (int j = 0; j < _w; ++j) buffer[j] = rhs[row * _w + j];
                    for (int i = 0; i < k; ++i)
                        Accumulate(buffer, y.Slice(i * _w, _w), -source[row * k + i]);
                    for (int j = 0; j < _w; ++j) left[j] += buffer[j] * buffer[j];
                }
                Write(left, result);
                return;
            }
            if (_op.Function == SingularValues || _op.Function == Svd && _op.Projection == 1)
            {
                Write(values, result);
                return;
            }
            if (_op.Function == Condition && Math.Abs(_op.Norm) == 2)
            {
                y[0] = _op.Norm > 0 ? values[0] / values[k - 1] : values[k - 1] / values[0];
                Write(y, result);
                return;
            }
            if (_op.Function is Rank or PseudoInverse)
            {
                double absolute = _op.AbsoluteInput ? Tolerance(data[1]) : _op.AbsoluteTolerance ?? 0;
                double relative = _op.RelativeInput ? Tolerance(data[_op.AbsoluteInput ? 2 : 1])
                    : _op.RelativeTolerance ?? (absolute > 0 ? 0 : rows * Math.ScaleB(1d, -23));
                double threshold = Math.Max(absolute, relative * values[0]);
                long rank = 0;
                for (int s = 0; s < k; ++s)
                {
                    _token.ThrowIfCancellationRequested();
                    if (!(values[s] > threshold)) continue;
                    ++rank;
                    if (_op.Function == Rank) continue;
                    double scale = 1 / (values[s] * values[s]);
                    for (int i = 0; i < _n; ++i)
                        for (int j = 0; j < _m; ++j)
                            y[i * _m + j] += scale * right[(wide ? j : i) * k + s] * a[(wide ? i : j) * k + s];
                }
                if (_op.Function == Rank) System.Runtime.InteropServices.MemoryMarshal.Write(result, in rank);
                else Write(y, result);
                return;
            }
            if (_op.Function == Condition)
            {
                double norm = Math.Abs(_op.Norm);
                double value = 0;
                if (values[k - 1] == 0) value = double.PositiveInfinity;
                else
                {
                    for (int s = 0; s < k; ++s)
                    {
                        _token.ThrowIfCancellationRequested();
                        double scale = 1 / (values[s] * values[s]);
                        for (int i = 0; i < k; ++i)
                            for (int j = 0; j < k; ++j)
                            {
                                left[i * k + j] += right[j * k + s] * a[i * k + s];
                                y[i * k + j] += scale * right[i * k + s] * a[j * k + s];
                            }
                    }
                    value = MatrixNorm(left, norm) * MatrixNorm(y, norm);
                }
                y[0] = value;
                Write(y, result);
                return;
            }

            bool u = _op.Projection == 0;
            bool large = u != wide;
            int height = large ? rows : k, width = _op.Full ? height : k;
            if (large)
            {
                for (int j = 0; j < width; ++j)
                {
                    _token.ThrowIfCancellationRequested();
                    if (j < k && values[j] > 0)
                        for (int i = 0; i < rows; ++i) left[i * width + j] = a[i * k + j] / values[j];
                    else CompleteColumn(left, rows, width, j);
                }
            }
            var factor = large ? left : right;
            if (u || _op.Transpose) Write(factor, result);
            else
            {
                for (int i = 0; i < height; ++i)
                    for (int j = 0; j < width; ++j) y[j * height + i] = factor[i * width + j];
                Write(y, result);
            }
        }

        private static double Tolerance(ReadOnlyMemory<byte> data)
        {
            float value = BitConverter.ToSingle(data.Span);
            return value >= 0 && float.IsFinite(value) ? value : throw Invalid();
        }

        private double MatrixNorm(ReadOnlySpan<double> a, double p)
        {
            double norm = _op.Norm < 0 ? double.PositiveInfinity : 0;
            for (int i = 0; i < _n; ++i)
            {
                double sum = 0;
                for (int j = 0; j < _n; ++j)
                {
                    double x = a[p == 1 ? j * _n + i : i * _n + j];
                    sum += p == 0 ? x * x : Math.Abs(x);
                }
                norm = p == 0 ? norm + sum : _op.Norm < 0 ? Math.Min(norm, sum) : Math.Max(norm, sum);
            }
            return p == 0 ? Math.Sqrt(norm) : norm;
        }

        private static void Jacobi(Span<double> a, Span<double> vectors, int rows, int k, bool eigen,
            CancellationToken token)
        {
            for (int sweep = 0; sweep < 64; ++sweep)
            {
                bool changed = false;
                for (int i = 0; i < k - 1; ++i)
                {
                    token.ThrowIfCancellationRequested();
                    for (int j = i + 1; j < k; ++j)
                    {
                        double x, y, z;
                        if (vectors.IsEmpty)
                        {
                            (x, y, z) = PackedProducts(a.Slice(i * rows, rows), a.Slice(j * rows, rows), token);
                        }
                        else
                        {
                            x = eigen ? a[i * k + i] : ColumnDot(a, rows, k, i, i);
                            y = eigen ? a[j * k + j] : ColumnDot(a, rows, k, j, j);
                            z = eigen ? a[i * k + j] : ColumnDot(a, rows, k, i, j);
                        }
                        double scale = eigen ? Math.Max(Math.Abs(x), Math.Abs(y)) : Math.Sqrt(x * y);
                        if (Math.Abs(z) <= 1e-14 * scale) continue;
                        double ratio = (y - x) / (2 * z);
                        double tangent = Math.CopySign(1, ratio) / (Math.Abs(ratio) + double.Hypot(1, ratio));
                        double c = 1 / Math.Sqrt(1 + tangent * tangent), s = c * tangent;
                        if (vectors.IsEmpty)
                            RotatePacked(a.Slice(i * rows, rows), a.Slice(j * rows, rows), c, s, token);
                        else
                        {
                            Rotate(a, rows, k, i, j, c, s);
                            Rotate(vectors, k, k, i, j, c, s);
                        }
                        if (eigen)
                        {
                            for (int r = 0; r < k; ++r)
                            {
                                double u = a[i * k + r], v = a[j * k + r];
                                a[i * k + r] = c * u - s * v;
                                a[j * k + r] = s * u + c * v;
                            }
                            a[i * k + j] = a[j * k + i] = 0;
                        }
                        changed = true;
                    }
                }
                if (!changed) return;
            }
            throw new InvalidDataException("Jacobi iteration did not converge.");
        }

        private static void Rotate(Span<double> matrix, int rows, int width, int a, int b, double c, double s)
        {
            for (int r = 0; r < rows; ++r)
            {
                int i = r * width + a, j = r * width + b;
                double x = matrix[i], y = matrix[j];
                matrix[i] = c * x - s * y;
                matrix[j] = s * x + c * y;
            }
        }

        private static void SwapColumns(Span<double> matrix, int rows, int width, int a, int b)
        {
            for (int r = 0; r < rows; ++r)
            {
                int i = r * width + a, j = r * width + b;
                (matrix[i], matrix[j]) = (matrix[j], matrix[i]);
            }
        }

        private static double ColumnDot(ReadOnlySpan<double> matrix, int rows, int width, int a, int b)
        {
            double sum = 0;
            for (int i = 0; i < rows; ++i) sum += matrix[i * width + a] * matrix[i * width + b];
            return sum;
        }

        private void CompleteColumn(Span<double> matrix, int rows, int width, int column)
        {
            // Pick the canonical basis vector with most energy left after projection.
            int best = 0;
            double bestLength = -1;
            for (int row = 0; row < rows; ++row)
            {
                double length = 1;
                for (int j = 0; j < column; ++j) length -= matrix[row * width + j] * matrix[row * width + j];
                if (length > bestLength) { bestLength = length; best = row; }
            }
            matrix[best * width + column] = 1;
            for (int pass = 0; pass < 2; ++pass)
                for (int j = 0; j < column; ++j)
                {
                    _token.ThrowIfCancellationRequested();
                    double dot = ColumnDot(matrix, rows, width, j, column);
                    for (int i = 0; i < rows; ++i) matrix[i * width + column] -= dot * matrix[i * width + j];
                }
            double norm = Math.Sqrt(ColumnDot(matrix, rows, width, column, column));
            if (!(norm > 0)) throw Invalid();
            for (int i = 0; i < rows; ++i) matrix[i * width + column] /= norm;
        }
    }
}
