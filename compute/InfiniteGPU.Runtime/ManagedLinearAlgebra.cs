using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.MatrixFunction;

namespace InfiniteGPU.Runtime;

/// <summary>Pure CPU implementation. Double accumulation, no native calls or shared mutable state.</summary>
internal static partial class ManagedLinearAlgebra
{
    internal static bool Supports(PortableOperation operation) =>
        operation is MatrixRoutine or NuclearNorm or FourierTransform or WindowedFourier or MatrixResultCopy or AffineSimulation or
            QuantizedTensorOperation or MovingQuantization or QuantizationSearch or SparseIndexTransform or
            SparseMatrix or RaggedBatch or PackedSequence;

    internal static void Run(PortableOperation operation, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Memory<byte> result, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length != inputs.Length || result.Length != output.Bytes) throw Invalid();
        for (int i = 0; i < inputs.Length; ++i)
            if (inputs[i].Bytes != data[i].Length || data[i].Span.Overlaps(result.Span)) throw Invalid();
        if (operation is QuantizedTensorOperation quantized)
        {
            QuantizedKernel.Run(quantized, inputs, data, output, result.Span, token);
            return;
        }
        if (operation is MatrixResultCopy)
        {
            if (inputs.Length != 1 || !inputs[0].Matches(output)) throw Invalid();
            if (output.IsAffineQuantized)
                AffineParameters.Validate(data[0].Span, output.ParameterCount, output.Type == ScalarType.Int8, token);
            data[0].CopyTo(result);
            return;
        }
        if (inputs.Any(spec => spec.IsAffineQuantized) || output.IsAffineQuantized) throw Invalid();
        if (operation is QuantizationSearch search)
        {
            if (!QuantizationBounds.Shape(search, inputs).Matches(output)) throw Invalid();
            var bounds = QuantizationBounds.Find(search, data[0].Span, token);
            BitConverter.TryWriteBytes(result.Span, search.Minimum ? bounds.Low : bounds.High);
            return;
        }
        if (operation is PackedSequence sequence)
        {
            PackedRows.Run(sequence, inputs, data, output, result.Span, token);
            return;
        }
        if (operation is RaggedBatch ragged)
        {
            RaggedKernel.Run(ragged, inputs, data, output, result.Span, token);
            return;
        }
        if (operation is SparseMatrix matrix)
        {
            SparseMatrixKernel.Run(matrix, inputs, data, output, result.Span, token);
            return;
        }
        if (operation is SparseIndexTransform sparse)
        {
            SparseIndexKernel.Run(sparse, inputs, data, output, result.Span, token);
            return;
        }
        if (operation is MovingQuantization observer)
        {
            ObserverKernel.Run(observer, inputs, data, output, result.Span, token);
            return;
        }
        if (operation is AffineSimulation simulation)
        {
            AffineKernel.Run(simulation, inputs, data, output, result.Span, token);
            return;
        }
        if (operation is NuclearNorm norm)
        {
            if (inputs.Length != 1) throw Invalid();
            var layout = new MatrixNormLayout(norm, inputs[0]);
            if (!output.Matches(layout.Output)) throw Invalid();
            MatrixKernel.Nuclear(layout, inputs[0], data[0].Span, result.Span, token);
            return;
        }
        if (operation is WindowedFourier windows)
        {
            FourierKernel.Run(windows, inputs, data, output, result, token);
            return;
        }
        if (operation is FourierTransform transform)
        {
            FourierKernel.Run(transform, inputs, data, output, result, token);
            return;
        }
        if (operation is not MatrixRoutine op) throw Invalid();
        var shape = new MatrixLayout(op, inputs);
        if (!output.Matches(shape.Output)) throw Invalid();
        if (op.RealCast)
        {
            RealConversion(op.Function, data[0].Span, result.Span, token);
            return;
        }
        if (op.ConvertsComplex)
        {
            ComplexPairs(op.Function, data, result.Span, token);
            return;
        }
        if (op.Function is ReluCell or TanhCell or GruCell or LstmCell)
        {
            CellGates(op, shape, data, result.Span, token);
            return;
        }
        if (op.Function == WrappedInt8)
        {
            WrappedWeightProduct(shape, data, result.Span, token);
            return;
        }
        if (op.Function == DynamicInt8)
        {
            ByteWeightProduct(shape, data, result.Span, token);
            return;
        }
        if (op.Function == WeightFp16)
        {
            HalfWeightProduct(shape, data, result.Span, token);
            return;
        }
        if (op.Function == DynamicInt4)
        {
            DynamicProduct(shape, op.Split, data, result.Span, token);
            return;
        }
        if (op.Tiled)
        {
            ApplyTiles(op, shape, inputs[0].Type, data[0].Span, data.Length == 2 ? data[1].Span : default,
                result.Span, default, token);
            return;
        }
        if (op.ScaledFloat8 || op.MixedPrecision)
        {
            DecodedProduct(op, shape, data, result.Span, token);
            return;
        }
        if (op.Structured)
        {
            Structured(op, shape, data, result.Span, token);
            return;
        }
        if (op.Function is PackInt4 or WeightInt4 or WeightInt4Split)
        {
            FourBit(op, shape, data, result.Span, token);
            return;
        }
        if (op.Function == WeightInt8)
        {
            ScaledProduct(shape, data, result.Span, token);
            return;
        }
        if (op.Function is IntegerProduct or LinearCombination)
        {
            Product(op.Function, shape, data, result.Span, token);
            return;
        }
        var buffers = new double[checked(shape.Capacity * shape.BufferCount + shape.Side)];
        var pivots = new int[shape.Side];
        int stride = output.Bytes / shape.Batch;
        var kernel = new MatrixKernel(op, shape, buffers, pivots, token);
        for (int batch = 0; batch < shape.Batch; ++batch)
        {
            token.ThrowIfCancellationRequested();
            if (batch > 0) Array.Clear(buffers);
            kernel.Execute(batch, data, result.Span.Slice(batch * stride, stride));
        }
    }

    internal static void SolveSystem(MatrixLayout layout, ReadOnlyMemory<byte>[] data, Span<byte> result,
        CancellationToken token)
    {
        var buffer = new double[checked(layout.Capacity * 5 + layout.Side)];
        var kernel = new MatrixKernel(new MatrixRoutine(Solve), layout, buffer, new int[layout.Side], token);
        kernel.Execute(0, data, result, sparseSystem: true);
    }

    private static void Product(MatrixFunction function, MatrixLayout shape, ReadOnlyMemory<byte>[] data,
        Span<byte> result, CancellationToken token)
    {
        int m = shape.Rows, n = shape.Columns, width = shape.Width;
        result.Clear();
        if (function == IntegerProduct)
        {
            var a = MemoryMarshal.Cast<byte, sbyte>(data[0].Span);
            var b = MemoryMarshal.Cast<byte, sbyte>(data[1].Span);
            var y = MemoryMarshal.Cast<byte, int>(result);
            for (int i = 0; i < m; ++i)
                for (int j = 0; j < n; ++j)
                {
                    token.ThrowIfCancellationRequested();
                    IntegerRow(a[i * n + j], b.Slice(j * width, width), y.Slice(i * width, width), token);
                }
            return;
        }
        var coefficients = MemoryMarshal.Cast<byte, float>(data[1].Span);
        var values = MemoryMarshal.Cast<byte, float>(data[0].Span);
        var target = MemoryMarshal.Cast<byte, float>(result);
        for (int i = 0; i < m; ++i)
            for (int j = 0; j < n; ++j)
            {
                token.ThrowIfCancellationRequested();
                var x = values.Slice(j * width, width);
                var y = target.Slice(i * width, width);
                float factor = coefficients[i * n + j];
                int k = 0;
                if (Vector.IsHardwareAccelerated)
                    for (; k <= width - Vector<float>.Count; k += Vector<float>.Count)
                        (new Vector<float>(x[k..]) * factor + new Vector<float>(y[k..])).CopyTo(y[k..]);
                for (; k < width; ++k) y[k] += factor * x[k];
            }
    }

    private static InvalidDataException Invalid() => new("Invalid matrix data or unsupported factorization.");

    private sealed partial class MatrixKernel
    {
        private readonly MatrixRoutine _op;
        private readonly int _m, _n, _k, _w, _batch;
        private readonly CancellationToken _token;
        private readonly int[] _pivots;
        private readonly Memory<double> _a, _b, _x, _y, _z, _tau, _tangent;

        internal MatrixKernel(MatrixRoutine op, MatrixLayout shape, double[] work, int[] pivots, CancellationToken token)
        {
            _op = op;
            _m = shape.Rows;
            _n = shape.Columns;
            _k = shape.Rank;
            _w = shape.Width;
            _batch = shape.Batch;
            _token = token;
            _pivots = pivots;
            int c = shape.Capacity;
            _a = work.AsMemory(0, c);
            _b = work.AsMemory(c, c);
            _x = work.AsMemory(2 * c, c);
            _y = work.AsMemory(3 * c, c);
            _z = work.AsMemory(4 * c, c);
            _tangent = work.AsMemory(5 * c, (shape.BufferCount - 5) * c);
            _tau = work.AsMemory(shape.BufferCount * c);
        }

        internal void Execute(int batch, ReadOnlyMemory<byte>[] data, Span<byte> result, bool sparseSystem = false)
        {
            var a = _a.Span;
            var b = _b.Span;
            var x = _x.Span;
            int p = _op.Projection;
            var f = _op.Function;
            if (sparseSystem) SparseMatrixKernel.LoadSystem(data[0].Span, _n, a, _token);
            else Load(data[0], batch, a, _m, _n, f is Determinant or LogDeterminant or RealLogDeterminant or MatrixExpGradient);
            if (f is Solve or CholeskySolve or TriangularSolve or LuSolve or ApplyHouseholder or TensorSolve or LdlSolve or LeastSquares)
                Load(data[^1], batch, b, _m, _w, _op.Right);
            if (f is LuUnpack or LuSolve)
            {
                MemoryMarshal.Cast<byte, int>(data[1].Span).Slice(batch * _k, _k).CopyTo(_pivots);
                for (int i = 0; i < _k; ++i)
                    if (_pivots[i] <= i || _pivots[i] > _m) throw Invalid();
            }

            int info = 0;
            switch (f)
            {
                case Eigen:
                    GeneralEigen(a, result);
                    return;
                case LdlFactor:
                    info = FactorLdl(a);
                    if (p == 0) Write(a, result);
                    else if (p == 1) WritePivots(result);
                    else WriteInfo(info, result);
                    return;
                case LdlSolve:
                    MemoryMarshal.Cast<byte, int>(data[1].Span).Slice(batch * _k, _k).CopyTo(_pivots);
                    SolveLdl(a, b);
                    Write(b, result);
                    return;
                case Cholesky:
                    info = FactorCholesky(a);
                    if (p == 1) { WriteInfo(info, result); return; }
                    Write(a, result);
                    return;
                case CholeskySolve:
                case CholeskyInverse:
                    int width = f == CholeskyInverse ? _n : _w;
                    if (f == CholeskyInverse) Identity(b, _n, _n);
                    Triangular(a, b, width, _op.Upper, _op.Upper, false);
                    Triangular(a, b, width, _op.Upper, !_op.Upper, false);
                    Write(b, result);
                    return;
                case TriangularSolve:
                    if (p == 1) { Write(a, result); return; }
                    Triangular(a, b, _w, _op.Upper, _op.Transpose != _op.Right, _op.UnitDiagonal);
                    WriteRhs(b, result);
                    return;
                case Inverse:
                case Solve:
                case TensorInverse:
                case TensorSolve:
                case LuSolve:
                    if (f != LuSolve) info = FactorLu(a);
                    if (p == 1) { WriteInfo(info, result); return; }
                    if (p == 2) { Write(a, result); return; }
                    if (p == 3) { WritePivots(result); return; }
                    bool inverse = f is Inverse or TensorInverse;
                    if (inverse) Identity(b, _n, _n);
                    SolveLu(a, b, inverse ? _n : _w, _op.Right != _op.Transpose);
                    WriteRhs(b, result);
                    return;
                case LuFactor:
                case Lu:
                case LuUnpack:
                    if (f != LuUnpack) info = FactorLu(a);
                    if (f == LuFactor)
                    {
                        if (p == 0) Write(a, result);
                        else if (p == 1) WritePivots(result);
                        else WriteInfo(info, result);
                        return;
                    }
                    Unpack(a, x);
                    Write(x, result);
                    return;
                case Determinant:
                case LogDeterminant:
                case RealLogDeterminant:
                    FactorLu(a);
                    int offset = f == Determinant ? 1 : 2;
                    if (p == offset) { Write(a, result); return; }
                    if (p == offset + 1) { WritePivots(result); return; }
                    double sign = 1, log = 0;
                    for (int i = 0; i < _n; ++i)
                    {
                        double diagonal = a[i * _n + i];
                        sign *= Math.Sign(diagonal) * (_pivots[i] == i + 1 ? 1 : -1);
                        log += Math.Log(Math.Abs(diagonal));
                    }
                    // Sum the pivot logarithms directly. Taking the logarithm
                    // after materializing a determinant could overflow or underflow.
                    x[0] = f switch
                    {
                        Determinant => sign * Math.Exp(log),
                        RealLogDeterminant => sign < 0 ? double.NaN : log,
                        _ => p == 0 ? sign : log
                    };
                    Write(x, result);
                    return;
                case MatrixExpGradient:
                    Load(data[1], batch, _z.Span, _m, _n, false);
                    Exp(a, b, x, _y.Span);
                    Write(_tangent.Span.Slice(a.Length, a.Length), result);
                    return;
                case MatrixExp:
                    Exp(a, b, x, _y.Span);
                    Write(x, result);
                    return;
                case PackedQr:
                case Qr:
                case HouseholderProduct:
                case ApplyHouseholder:
                    Orthogonal(batch, data, result);
                    return;
                case SymmetricEigen:
                case Svd:
                case SingularValues:
                case Rank:
                case PseudoInverse:
                case Condition:
                case LeastSquares:
                    Spectral(data, result, batch);
                    return;
                default:
                    throw Invalid();
            }
        }

        private static void Load(ReadOnlyMemory<byte> bytes, int batch, Span<double> destination,
            int rows, int columns, bool transpose)
        {
            int length = rows * columns;
            var values = MemoryMarshal.Cast<byte, float>(bytes.Span).Slice(batch * length, length);
            for (int i = 0; i < length; ++i)
            {
                float value = values[transpose ? i % columns * rows + i / columns : i];
                if (!float.IsFinite(value)) throw Invalid();
                destination[i] = value;
            }
        }

        private static void Write(ReadOnlySpan<double> source, Span<byte> result)
        {
            var values = MemoryMarshal.Cast<byte, float>(result);
            for (int i = 0; i < values.Length; ++i) values[i] = (float)source[i];
        }

        private void WriteRhs(ReadOnlySpan<double> b, Span<byte> result)
        {
            if (!_op.Right) { Write(b, result); return; }
            var values = MemoryMarshal.Cast<byte, float>(result);
            for (int j = 0; j < _w; ++j)
                for (int i = 0; i < _m; ++i) values[j * _m + i] = (float)b[i * _w + j];
        }

        private static void WriteInfo(int info, Span<byte> result) => MemoryMarshal.Write(result, in info);

        private void WritePivots(Span<byte> result) => _pivots.AsSpan(0, _k).CopyTo(MemoryMarshal.Cast<byte, int>(result));

        private static void Identity(Span<double> output, int rows, int columns)
        {
            output[..(rows * columns)].Clear();
            for (int i = 0; i < Math.Min(rows, columns); ++i) output[i * columns + i] = 1;
        }

        private static void Accumulate(Span<double> result, ReadOnlySpan<double> row, double factor)
        {
            if (row.Length < result.Length) throw Invalid();
            int j = 0;
            if (Vector512.IsHardwareAccelerated && result.Length >= Vector512<double>.Count)
            {
                var weight = Vector512.Create(factor);
                for (; j <= result.Length - Vector512<double>.Count; j += Vector512<double>.Count)
                {
                    var x = Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(row), (nuint)j);
                    var y = Vector512.LoadUnsafe(ref MemoryMarshal.GetReference(result), (nuint)j);
                    Vector512.StoreUnsafe(y + weight * x, ref MemoryMarshal.GetReference(result), (nuint)j);
                }
            }
            if (Vector.IsHardwareAccelerated)
                for (; j <= result.Length - Vector<double>.Count; j += Vector<double>.Count)
                    (new Vector<double>(result[j..]) + factor * new Vector<double>(row[j..])).CopyTo(result[j..]);
            for (; j < result.Length; ++j) result[j] += factor * row[j];
        }
    }
}
