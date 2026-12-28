using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.MatrixFunction;

namespace InfiniteGPU.Runtime;

/// <summary>Shape and scratch contract shared by admission, work estimation and the CPU runner.</summary>
internal sealed class MatrixLayout
{
    internal int Rows { get; }
    internal int Columns { get; }
    internal int Batch { get; } = 1;
    internal int Width { get; } = 1;
    internal bool HighNibbleFirst { get; }
    internal int Capacity { get; }
    internal int Rank => Math.Min(Rows, Columns);
    internal int Side => Math.Max(Rows, Columns);
    internal TensorSpec Output { get; }
    internal long Workspace { get; }
    internal int BufferCount { get; } = 5;
    internal long Work { get; }
    internal const int HalfTile = 16;
    internal const int StructuredTile = 64;
    // A single row consumes every decoded column exactly once. Reuse its
    // storage immediately. Keep K contiguous and complete for each Dot.
    internal int DecodedColumns => Rows == 1 ? 1 : Math.Min(Width, Columns switch
    {
        <= 4096 => StructuredTile,
        <= 8192 => 32,
        <= 16384 => 16,
        _ => 8
    });
    internal const int GateTile = 1024;
    internal const int PairTile = 128;

    internal static int PairScratch(MatrixFunction function, int count) =>
        Math.Min(count, PairTile) * (function switch
        {
            Polar or PhaseAngle => 2 * sizeof(float),
            IsReal => sizeof(float),
            RoundComplexHalf => 2 * sizeof(ushort),
            _ => 0
        });

    internal MatrixLayout(MatrixRoutine op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length)) throw Invalid();
        var a = inputs[0];
        var dims = a.Dimensions.AsSpan();
        var f = op.Function;
        int port = op.Projection;
        if (op.Right && f is not (Solve or TriangularSolve or LuSolve or ApplyHouseholder) ||
            op.Transpose && f is not (TriangularSolve or LuSolve or ApplyHouseholder or Svd) ||
            op.Upper && f is not (Cholesky or CholeskyInverse or CholeskySolve or TriangularSolve or SymmetricEigen) ||
            op.Full && f is not (Qr or Svd) || op.UnitDiagonal && f != TriangularSolve ||
            op.Hermitian && f is not (MatrixFunction.Rank or PseudoInverse or LdlFactor or LdlSolve) ||
            (op.AbsoluteInput || op.RelativeInput || op.AbsoluteTolerance != null) && f is not (MatrixFunction.Rank or PseudoInverse) ||
            op.RelativeTolerance != null && f is not (MatrixFunction.Rank or PseudoInverse or LeastSquares) ||
            op.RelativeTolerance != null && op.RelativeInput || op.AbsoluteTolerance != null && op.AbsoluteInput)
            throw Invalid();
        if (op.Tiled)
        {
            bool choose = f is SparseTile or SparseAbsTile;
            if (!BitConverter.IsLittleEndian || op.Split != 2 || op.Norm != 2 || !op.CheckErrors ||
                inputs.Any(x => x.IsAffineQuantized || x.VariableAxis != null) ||
                a.Type is not (ScalarType.Float16 or ScalarType.BFloat16) ||
                dims.Length != 2 || dims[0] % 64 != 0 || dims[1] % 64 != 0 ||
                !choose && (inputs[1].Type != ScalarType.UInt8 ||
                    !inputs[1].Dimensions.AsSpan().SequenceEqual([dims[0] / 8, dims[1] / 8, 8L])))
                throw Invalid();
            Rows = (int)dims[0];
            Columns = (int)dims[1];
            Output = (f, port) switch
            {
                (SparseTile or SparseAbsTile or ApplyTile, 0) => new(a.Type, [Rows, Columns / 2]),
                (SparseTile or SparseAbsTile, 1) => new(ScalarType.Int16, [Rows, 2, Columns / 32]),
                (SparseTile or SparseAbsTile, 2) or (ApplyTile, 1) => new(a.Type, [Columns, Rows / 2]),
                (SparseTile or SparseAbsTile, 3) => new(ScalarType.Int16, [Columns, 2, Rows / 32]),
                (SparseTile or SparseAbsTile, 4) => new(ScalarType.UInt8, [Rows / 8, Columns / 8, 8]),
                (ApplyTileDense, 0) => a,
                _ => throw Invalid()
            };
            Workspace = choose ? 16 * sizeof(uint) : 0;
            Work = (long)Rows * Columns * (choose ? 16 : 3);
            return;
        }
        if (op.MixedPrecision)
        {
            if (port != 0 || !BitConverter.IsLittleEndian || !op.CheckErrors || op.Norm != 2 || op.Split != 2 ||
                inputs.Any(x => x.IsAffineQuantized || x.VariableAxis != null) ||
                a.Type is not (ScalarType.Float16 or ScalarType.BFloat16) || dims.Length is < 2 or > 8 ||
                inputs[1].Type != ScalarType.UInt8 || inputs[1].Dimensions is not [var k, var physical] ||
                inputs[2].Type != a.Type || inputs[2].Dimensions is not [var n] ||
                k != dims[^1] || k % 64 != 0 || n % 64 != 0 || k > 65536 ||
                physical != n && physical * 2 != n ||
                inputs.Length == 4 && !inputs[3].Matches(inputs[2])) throw Invalid();
            Columns = (int)k;
            Rows = a.Bytes / sizeof(ushort) / Columns;
            Width = (int)n;
            Output = new(a.Type, [.. dims[..^1], n]);
            Workspace = sizeof(float) * Columns * (1 + DecodedColumns) +
                (a.Type == ScalarType.Float16 ? 64 * sizeof(ushort) : 0);
            Work = checked((long)Rows * Width * (2L * Columns + 6) + 4L * Columns * Width + a.Bytes);
            return;
        }
        if (op.ScaledFloat8)
        {
            bool grouped = f == GroupedFloat8;
            var rhs = inputs[1].Dimensions;
            if (op.Split != 2 || op.Norm != 2 || !op.CheckErrors || port != 0 ||
                inputs.Any(x => x.IsAffineQuantized || x.VariableAxis != null) ||
                a.Type != ScalarType.Float8E4M3FN || inputs[1].Type != ScalarType.Float8E4M3FN ||
                inputs[2].Type != ScalarType.Float32 || inputs[3].Type != ScalarType.Float32 ||
                dims.Length != (grouped ? 3 : 2) || rhs.Length != dims.Length ||
                dims[^1] != rhs[^2] || grouped && (dims[0] != rhs[0] || dims[1] % 16 != 0) ||
                dims[^1] % 16 != 0 || rhs[^1] % 16 != 0 || dims[^1] > 65536) throw Invalid();
            Rows = (int)dims[^2];
            Columns = (int)dims[^1];
            Width = (int)rhs[^1];
            Batch = grouped ? (int)dims[0] : 1;
            if (grouped
                ? !inputs[2].Dimensions.AsSpan().SequenceEqual([Batch, (long)Rows]) ||
                    !inputs[3].Dimensions.AsSpan().SequenceEqual([Batch, (long)Width])
                : inputs[2].Bytes != sizeof(float) || inputs[3].Bytes != sizeof(float)) throw Invalid();
            Output = grouped ? new(ScalarType.BFloat16, [Batch, Rows, Width]) : new(ScalarType.Float32, [Rows, Width]);
            Workspace = sizeof(float) * Columns * (1 + DecodedColumns);
            Work = checked((long)Batch * Rows * Width * (2L * Columns + 2) + a.Bytes + inputs[1].Bytes);
            return;
        }
        if (op.Structured)
        {
            bool encode = f == PackStructured;
            bool dense = f == PairedStructuredProduct;
            if (op.Split != 2 || op.Norm != 2 || !op.CheckErrors || port > (encode ? 1 : 0) ||
                inputs.Any(x => x.IsAffineQuantized || x.VariableAxis != null) ||
                a.Type != ScalarType.Int8 || dims.Length != 2 || dims[0] % 16 != 0 ||
                dims[0] <= 0 || dims[1] <= 0 || dims[1] > 131072) throw Invalid();
            Rows = (int)dims[0];
            Columns = checked((int)dims[1] * (encode || dense ? 1 : 2));
            // Metadata consists of pairs of columns, each encoding 32 lanes.
            // Bound K so even -128 * -128 in every occupied lane fits Int32.
            if (Columns % 64 != 0 || Columns > 131072) throw Invalid();
            if (encode)
            {
                Output = port == 0 ? new(ScalarType.Int8, [Rows, Columns / 2]) :
                    new(ScalarType.Int32, [Rows, Columns / 32]);
                Work = (long)Rows * Columns;
                return;
            }
            if (!dense && (inputs[1].Type != ScalarType.Int32 ||
                !inputs[1].Dimensions.AsSpan().SequenceEqual([Rows, Columns / 32L]))) throw Invalid();
            if (dense && Rows % 32 != 0) throw Invalid();
            var other = inputs[dense ? 1 : 2];
            bool linear = f == StructuredLinear;
            if (other.Type != ScalarType.Int8 || other.Dimensions.Length != 2 ||
                other.Dimensions[linear ? 1 : 0] != Columns ||
                inputs.Length == 4 && (inputs[3].Type != ScalarType.Int32 || inputs[3].Dimensions.Length != 1 ||
                    inputs[3].Dimensions[0] != Rows)) throw Invalid();
            Width = checked((int)other.Dimensions[linear ? 0 : 1]);
            if (Width <= 0 || Width % 16 != 0) throw Invalid();
            Output = new(ScalarType.Int32, linear ? [Width, Rows] : [Rows, Width]);
            Workspace = linear ? Math.Min(Width, StructuredTile) * (Columns + sizeof(int)) : 0;
            Work = checked((long)Rows * Columns * (Width + 1L) + (linear ? other.Bytes : 0) +
                (inputs.Length == 4 ? (long)Rows * Width : 0));
            return;
        }
        if (f == PackInt4)
        {
            if (port != 0 || a.Type != ScalarType.Int32 || op.Split is not (2 or 4 or 8) ||
                dims.Length != 2 || dims[0] % 16 != 0 || dims[1] % 2 != 0) throw Invalid();
            Rows = (int)dims[0];
            Columns = (int)dims[1];
            Output = new(ScalarType.UInt8, [Rows, Columns / 2]);
            Work = (long)Rows * Columns;
            return;
        }
        if (f == IntegerProduct)
        {
            if (port != 0 || dims.Length != 2 || inputs[1].Dimensions.Length != 2 ||
                inputs.Any(x => x.Type != ScalarType.Int8) || inputs[1].Dimensions[0] != dims[1]) throw Invalid();
            Rows = (int)dims[0];
            Columns = (int)dims[1];
            Width = (int)inputs[1].Dimensions[1];
            Output = new(ScalarType.Int32, [Rows, Width]);
            Work = 2L * Rows * Columns * Width;
            return;
        }
        if (op.ConvertsComplex)
        {
            if (port != 0 || inputs.Any(x => x.VariableAxis != null || x.IsAffineQuantized))
                throw Invalid();
            Output = f switch
            {
                JoinComplex or Polar when a.Type == ScalarType.Float32 && a.Matches(inputs[1]) =>
                    new(ScalarType.Complex64, dims),
                AsComplex when a.Type == ScalarType.Float32 && !dims.IsEmpty && dims[^1] == 2 =>
                    new(ScalarType.Complex64, dims[..^1]),
                AsPair when a.Type == ScalarType.Complex64 => a.PhysicalPort(),
                Conjugate or RoundComplexHalf when a.Type == ScalarType.Complex64 => a,
                PhaseAngle or ImaginaryPart when a.Type == ScalarType.Complex64 => new(ScalarType.Float32, dims),
                IsReal when a.Type == ScalarType.Complex64 => new(ScalarType.Bool, dims),
                _ => throw Invalid()
            };
            if (dims.Length > 8 || Output.Dimensions.Length > 8) throw Invalid();
            int complexCount = (a.Type == ScalarType.Complex64 ? a.Bytes : Output.Bytes) / 8;
            Workspace = PairScratch(f, complexCount);
            Work = (long)complexCount * (f == Polar ? 4 : 1);
            return;
        }
        if (a.Type != ScalarType.Float32) throw Invalid();
        if (op.RealCast)
        {
            if (port != 0 || a.VariableAxis.HasValue) throw Invalid();
            Output = f == TruncateToInt32 ? new(ScalarType.Int32, dims) : a;
            Work = a.Bytes / sizeof(float);
            Workspace = f == RoundHalf ? Math.Min(Work, 2 * PairTile) * sizeof(ushort) : 0;
            return;
        }
        if (f is ReluCell or TanhCell or GruCell or LstmCell)
        {
            int gates = f switch { GruCell => 3, LstmCell => 4, _ => 1 };
            if (port > (f == LstmCell ? 1 : 0) || dims.Length != 2 || dims[1] % gates != 0 ||
                inputs.Any(x => x.VariableAxis != null || x.Type != ScalarType.Float32) ||
                !a.Matches(inputs[1]) || inputs[2].Dimensions is not [var count, var hidden] ||
                count != dims[0] || hidden != dims[1] / gates ||
                f == LstmCell && !inputs[2].Matches(inputs[3])) throw Invalid();
            Rows = (int)count;
            Columns = (int)hidden;
            Width = (int)dims[1];
            Output = inputs[2];
            Workspace = (f switch { GruCell => 2L, LstmCell => 1L, _ => 0L }) *
                Math.Min(GateTile, Columns) * sizeof(float);
            Work = (long)Rows * Columns * (f switch { GruCell => 10, LstmCell => port == 0 ? 13 : 9, _ => 2 });
            return;
        }
        if (f == WrappedInt8)
        {
            if (port != 0 || dims.Length < 2 || dims[^1] > int.MaxValue / (256 * 255) ||
                inputs.Any(x => x.IsAffineQuantized || x.VariableAxis != null) ||
                inputs[3].Type != ScalarType.Float32 || inputs[3].Dimensions is not [var ny, var kx] ||
                kx != dims[^1] || inputs[6].Type != ScalarType.Float32 ||
                !inputs[6].Dimensions.AsSpan().SequenceEqual([ny]) ||
                !AffinePair(1) || !AffinePair(4) || !AffinePair(7)) throw Invalid();
            Columns = checked((int)kx);
            Width = checked((int)ny);
            Rows = a.Bytes / sizeof(float) / Columns;
            Output = new(ScalarType.Float32, [.. dims[..^1], Width]);
            Workspace = (long)Columns * (1 + Width) + (long)Width * sizeof(int);
            Work = checked((long)Rows * (7L * Columns + (2L * Columns + 12L) * Width) + 10L * Width * Columns);
            return;

            bool AffinePair(int start) =>
                inputs[start] is { Type: ScalarType.Float32, Dimensions.Length: 0 } &&
                inputs[start + 1] is { Type: ScalarType.Int64, Dimensions.Length: 0 };
        }
        if (f == DynamicInt8)
        {
            if (port != 0 || dims.Length < 2 || dims[^1] > int.MaxValue / (256 * 255) ||
                inputs.Any(x => x.IsAffineQuantized || x.VariableAxis != null) ||
                inputs[1].Type != ScalarType.Int8 || inputs[1].Dimensions is not [var n8, var k8] ||
                k8 != dims[^1] || inputs[2].Type != ScalarType.Int32 || inputs[3].Type != ScalarType.Float32 ||
                !inputs[2].Dimensions.AsSpan().SequenceEqual([n8]) ||
                !inputs[3].Dimensions.AsSpan().SequenceEqual([n8]) ||
                inputs[4].Type != ScalarType.Float32 || inputs[4].Dimensions.Length != 0 ||
                inputs[5].Type != ScalarType.Int32 || inputs[5].Dimensions.Length != 0) throw Invalid();
            Columns = checked((int)k8);
            Width = checked((int)n8);
            Rows = a.Bytes / sizeof(float) / Columns;
            Output = new(ScalarType.Float32, [.. dims[..^1], Width]);
            Workspace = Columns;
            Work = checked((long)Rows * (7L * Columns + (2L * Columns + 5L) * Width) + 3L * Width * Columns);
            return;
        }
        if (f == WeightFp16)
        {
            if (port != 0 || dims.Length < 2 || inputs.Any(x => x.Type != ScalarType.Float32 ||
                    x.IsAffineQuantized || x.VariableAxis != null) ||
                inputs[1].Dimensions is not [var outputs, var depth] || depth != dims[^1] ||
                inputs.Length == 3 && !inputs[2].Dimensions.AsSpan().SequenceEqual([outputs])) throw Invalid();
            Columns = checked((int)depth);
            Rows = a.Bytes / sizeof(float) / Columns;
            Width = checked((int)outputs);
            Output = new(ScalarType.Float32, [.. dims[..^1], Width]);
            Workspace = checked(sizeof(float) * Columns * Math.Min(HalfTile, Width));
            Work = checked((2L * Rows + 3L) * Width * Columns + (inputs.Length == 3 ? (long)Rows * Width : 0));
            return;
        }
        if (f == DynamicInt4)
        {
            // External bytes are logical pairs of biased signed nibbles.
            // Never infer them from an execution provider's opaque packed buffer.
            if (port != 0 || dims.Length != 2 || dims[1] % 4 != 0 ||
                dims[1] > int.MaxValue / (255 * 8) || op.Split <= 0 ||
                dims[1] % op.Split != 0 || op.Split != dims[1] && op.Split % 32 != 0 ||
                inputs.Any(x => x.IsAffineQuantized || x.VariableAxis != null) ||
                inputs[1].Type != ScalarType.UInt8 || inputs[1].Dimensions is not [var channels, var pairs] ||
                pairs != dims[1] / 2 || inputs[2].Type != ScalarType.Float32 ||
                inputs[2].Dimensions.Length is not (1 or 2) ||
                inputs[2].Dimensions[0] != channels ||
                inputs[2].Bytes / sizeof(float) != channels * (dims[1] / op.Split) ||
                inputs.Length == 4 && (inputs[3].Type != ScalarType.Float32 ||
                    !inputs[3].Dimensions.AsSpan().SequenceEqual([channels]))) throw Invalid();
            Rows = checked((int)dims[0]);
            Columns = checked((int)dims[1]);
            Width = checked((int)channels);
            Output = new(ScalarType.Float32, [Rows, Width]);
            Workspace = sizeof(short) * Columns;
            Work = checked((long)Rows * (7L * Columns + (5L * Columns + 2L * Columns / op.Split + 2) * Width));
            return;
        }
        if (f == WeightInt4Split)
        {
            if (port != 0 || !BitConverter.IsLittleEndian || !op.CheckErrors || op.Norm != 2 ||
                dims.Length != 2 || op.Split < 32 || op.Split % 32 != 0 || dims[1] % op.Split != 0 ||
                inputs.Any(x => x.IsAffineQuantized || x.VariableAxis != null) ||
                inputs[1].Type != ScalarType.Int32 || inputs[1].Dimensions is not [var n, var words] ||
                words != dims[1] / 8 || inputs[2].Type != ScalarType.Float32 ||
                inputs[3].Type != ScalarType.Int8 ||
                !inputs[2].Dimensions.AsSpan().SequenceEqual([dims[1] / op.Split, n]) ||
                !inputs[3].Dimensions.AsSpan().SequenceEqual(inputs[2].Dimensions.AsSpan())) throw Invalid();
            Rows = (int)dims[0];
            Columns = (int)dims[1];
            Width = (int)n;
            Output = new(ScalarType.Float32, [Rows, Width]);
            Workspace = Math.Min(256, op.Split) * sizeof(float);
            Work = checked((2L * Rows + 4L) * Width * Columns);
            return;
        }
        if (f == WeightInt4)
        {
            HighNibbleFirst = inputs[1].Type == ScalarType.UInt8;
            if (port != 0 || dims.Length != 2 || op.Split is not (32 or 64 or 128 or 256) || dims[1] % op.Split != 0 ||
                !HighNibbleFirst && inputs[1].Type != ScalarType.Int32 || inputs[1].Dimensions is not [var rows, var codeWidth] ||
                inputs.Any(x => x.IsAffineQuantized || x.VariableAxis != null) || rows % 16 != 0 ||
                codeWidth != dims[1] / (HighNibbleFirst ? 2 : 1) || inputs[2].Type != ScalarType.Float32 ||
                !inputs[2].Dimensions.AsSpan().SequenceEqual([dims[1] / op.Split, rows, 2L])) throw Invalid();
            Rows = (int)dims[0];
            Columns = (int)dims[1];
            Width = (int)rows;
            Output = new(ScalarType.Float32, [Rows, Width]);
            if (HighNibbleFirst) Workspace = op.Split * sizeof(float);
            Work = checked(5L * Columns * Rows * Width);
            return;
        }
        if (f == WeightInt8)
        {
            if (port != 0 || dims.Length != 2 || inputs[1].Type != ScalarType.Int8 ||
                inputs[1].Dimensions.Length != 2 || inputs[1].Dimensions[1] != dims[1] ||
                inputs[2].Type != ScalarType.Float32 || inputs[2].Dimensions.Length != 1 ||
                inputs[2].Dimensions[0] != inputs[1].Dimensions[0]) throw Invalid();
            Rows = (int)dims[0];
            Columns = (int)dims[1];
            Width = (int)inputs[1].Dimensions[0];
            Output = new(ScalarType.Float32, [Rows, Width]);
            Work = checked((2L * Columns + 1) * Rows * Width);
            return;
        }
        if (f == LinearCombination)
        {
            if (port != 0 || dims.Length < 1 || inputs[1].Type != ScalarType.Float32 ||
                inputs[1].Dimensions.Length != 2 || inputs[1].Dimensions[1] != dims[0]) throw Invalid();
            Rows = (int)inputs[1].Dimensions[0];
            Columns = (int)dims[0];
            Width = a.Bytes / sizeof(float) / Columns;
            Output = new(ScalarType.Float32, [Rows, .. dims[1..]]);
            Work = 2L * Rows * Columns * Width;
            return;
        }
        if (dims.Length < 2) throw Invalid();
        if (f is TensorInverse or TensorSolve)
        {
            int split = f == TensorInverse ? op.Split : inputs[1].Dimensions.Length;
            if (split <= 0 || split >= dims.Length || port != 0) throw Invalid();
            Rows = 1;
            foreach (long axis in dims[..split]) Rows = checked(Rows * (int)axis);
            Columns = a.Bytes / sizeof(float) / Rows;
            if (Rows != Columns) throw Invalid();
            if (f == TensorSolve)
            {
                if (inputs[1].Type != ScalarType.Float32 || !inputs[1].Dimensions.AsSpan().SequenceEqual(dims[..split])) throw Invalid();
                Output = new(ScalarType.Float32, dims[split..]);
            }
            else Output = new(ScalarType.Float32, [.. dims[split..], .. dims[..split]]);
        }
        else
        {
            Rows = (int)dims[^2];
            Columns = (int)dims[^1];
            Batch = a.Bytes / sizeof(float) / Rows / Columns;
            var batch = dims[..^2].ToArray();
            int k = Rank, m = Rows, n = Columns;
            TensorSpec Shape(params ReadOnlySpan<long> axes) => new(ScalarType.Float32, [.. batch, .. axes]);
            TensorSpec Info() => new(ScalarType.Int32, batch);
            TensorSpec Pivots() => new(ScalarType.Int32, [.. batch, k]);
            if (m != n && (f is not (LuFactor or Lu or LuUnpack or Qr or PackedQr or HouseholderProduct or
                ApplyHouseholder or SingularValues or Svd or MatrixFunction.Rank or PseudoInverse or Condition or LeastSquares) ||
                op.Hermitian || f == Condition && Math.Abs(op.Norm) != 2)) throw Invalid();
            if ((f is LuUnpack or LuSolve or LdlSolve) && !Pivots().Matches(inputs[1])) throw Invalid();
            if (f == MatrixExpGradient && !a.Matches(inputs[1])) throw Invalid();
            if (f == Eigen && n > 2)
                throw new NotSupportedException("General eigendecomposition currently supports orders one and two.");
            if (f == LeastSquares && (m <= n || op.RelativeTolerance is { } cutoff &&
                (!double.IsFinite(cutoff) || cutoff < 0)))
                throw new NotSupportedException("A least-squares projection requires a nonempty residual extent.");
            if (f is HouseholderProduct or ApplyHouseholder)
            {
                if (inputs[1].Dimensions.Length != batch.Length + 1 || inputs[1].Dimensions[^1] > k ||
                    !Shape(inputs[1].Dimensions[^1]).Matches(inputs[1]) || f == HouseholderProduct && m < n)
                    throw Invalid();
            }
            if (f is MatrixFunction.Rank or PseudoInverse)
            {
                if (inputs.Skip(1).Any(t => t.Type != ScalarType.Float32 || t.Bytes != sizeof(float)) ||
                    op.AbsoluteTolerance is { } at && (!double.IsFinite(at) || at < 0) ||
                    op.RelativeTolerance is { } rt && (!double.IsFinite(rt) || rt < 0)) throw Invalid();
            }
            if (f == Condition && Math.Abs(op.Norm) is not (1 or 2 or double.PositiveInfinity or 0)) throw Invalid();
            bool vectorRhs = f is Solve or LeastSquares && !op.Right && Shape(m).Matches(inputs[^1]);
            if (f is TriangularSolve or Solve or CholeskySolve or LuSolve or ApplyHouseholder or LdlSolve or LeastSquares)
            {
                var b = inputs[^1];
                var shape = b.Dimensions.AsSpan();
                if (!vectorRhs)
                {
                    if (shape.Length != dims.Length || b.Type != ScalarType.Float32 ||
                        !shape[..^2].SequenceEqual(batch) || shape[op.Right ? ^1 : ^2] != m) throw Invalid();
                    Width = (int)shape[op.Right ? ^2 : ^1];
                }
            }

            Output = (f, port) switch
            {
                (Cholesky or Inverse or MatrixExp or MatrixExpGradient or CholeskyInverse, 0) => a,
                (Cholesky or Inverse or Solve, 1) or (LuFactor or LdlFactor, 2) => Info(),
                (CholeskySolve or TriangularSolve or Solve or LuSolve or ApplyHouseholder or LdlSolve, 0) => inputs[^1],
                (TriangularSolve, 1) or (Solve, 2) => a,
                (Solve, 3) => Pivots(),
                (LuFactor or LdlFactor or PackedQr or HouseholderProduct, 0) => a,
                (LuFactor or LdlFactor, 1) => Pivots(),
                (Eigen, 0) => new(ScalarType.Complex64, [.. batch, n]),
                (Eigen, 1) => new(ScalarType.Complex64, [.. batch, n, n]),
                (LeastSquares, 0) => vectorRhs ? Shape(n) : Shape(n, Width),
                (LeastSquares, 1) => vectorRhs ? Shape() : Shape(Width),
                (LeastSquares, 2) => new(ScalarType.Int64, batch),
                (LeastSquares, 3) => Shape(n),
                (Lu or LuUnpack, 0) => Shape(m, m),
                (Lu or LuUnpack, 1) => Shape(m, k),
                (Lu or LuUnpack, 2) => Shape(k, n),
                (Determinant or LogDeterminant or RealLogDeterminant or Condition, 0) or (LogDeterminant, 1) => Shape(),
                (Determinant, 1) or (LogDeterminant, 2) => a,
                (Determinant, 2) or (LogDeterminant, 3) => Pivots(),
                (Qr, 0) => Shape(m, op.Full ? m : k),
                (Qr, 1) => Shape(op.Full ? m : k, n),
                (PackedQr, 1) or (SymmetricEigen or SingularValues, 0) or (Svd, 1) => Shape(k),
                (SymmetricEigen, 1) => a,
                (Svd, 0) => Shape(m, op.Full ? m : k),
                (Svd, 2) => op.Transpose ? Shape(n, op.Full ? n : k) : Shape(op.Full ? n : k, n),
                (MatrixFunction.Rank, 0) => new(ScalarType.Int64, batch),
                (PseudoInverse, 0) => Shape(n, m),
                _ => throw Invalid()
            };
        }
        // Per-batch reusable buffers, including complete bases only for orthogonal decompositions.
        long matrix = (long)Rows * Columns;
        if (f is Lu or LuUnpack && port == 0) matrix = Math.Max(matrix, (long)Rows * Rows);
        if (f is Qr or Svd && op.Full) matrix = Math.Max(matrix, Output.Bytes / sizeof(float));
        long capacity = Math.Max(matrix, (long)Rows * Width);
        if (f == MatrixExpGradient) BufferCount = 8;
        Workspace = checked((BufferCount * capacity + Side) * sizeof(double) + Side * sizeof(int));
        if (Workspace > int.MaxValue) throw Invalid();
        Capacity = (int)capacity;
        long passes = f switch
        {
            MatrixExp => 320,
            MatrixExpGradient => 960,
            SymmetricEigen or Svd or SingularValues or MatrixFunction.Rank or PseudoInverse or Condition or LeastSquares => 512,
            _ => 8
        };
        Work = checked(passes * Batch * capacity * Rank);
    }

    private static InvalidDataException Invalid() => new("Unsupported matrix dimensions, element type or projection.");
}
