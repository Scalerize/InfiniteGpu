namespace InfiniteGPU.Compute.Operators;

public sealed record MatrixResultCopy() : PortableOperation(OperationKind.Identity)
{
    public override bool Accepts(int inputs) => inputs == 1;
}

public enum MatrixFunction
{
    Cholesky, CholeskyInverse, CholeskySolve, TriangularSolve, Inverse, Solve, LuFactor, Lu,
    LuUnpack, LuSolve, Determinant, LogDeterminant, MatrixExp, TensorInverse, TensorSolve,
    Qr, PackedQr, HouseholderProduct, ApplyHouseholder, SymmetricEigen, SingularValues,
    Svd, Rank, PseudoInverse, Condition, LinearCombination, IntegerProduct,
    LdlFactor, LdlSolve, LeastSquares, Eigen, WeightInt8, PackInt4, WeightInt4, DynamicInt4, WeightFp16, DynamicInt8,
    WrappedInt8, ReluCell, TanhCell, GruCell, LstmCell, RealLogDeterminant,
    Conjugate, Polar, PhaseAngle, JoinComplex, ImaginaryPart, IsReal, AsComplex, AsPair, RoundComplexHalf,
    RoundHalf, RoundByte, RoundSignedByte, RoundShort, TruncateToInt32, MatrixExpGradient,
    PackStructured, StructuredProduct, StructuredLinear, PairedStructuredProduct, ScaledFloat8, GroupedFloat8,
    SparseTile, SparseAbsTile, ApplyTile, ApplyTileDense,
    MixedProduct, MixedProductRelu, MixedProductSilu, WeightInt4Split
}

/// <summary>One typed result of a pure matrix operation. No input aliases an output.</summary>
public sealed record MatrixRoutine : PortableOperation
{
    public MatrixFunction Function { get; }
    public bool ScaledFloat8 => Function is MatrixFunction.ScaledFloat8 or MatrixFunction.GroupedFloat8;
    public bool MixedPrecision => Function is MatrixFunction.MixedProduct or MatrixFunction.MixedProductRelu or MatrixFunction.MixedProductSilu;
    public bool Tiled => Function is MatrixFunction.SparseTile or MatrixFunction.SparseAbsTile or
        MatrixFunction.ApplyTile or MatrixFunction.ApplyTileDense;
    public bool Structured => Function is MatrixFunction.PackStructured or MatrixFunction.StructuredProduct or
        MatrixFunction.StructuredLinear or MatrixFunction.PairedStructuredProduct;
    public bool RealCast => Function is MatrixFunction.RoundHalf or MatrixFunction.RoundByte or
        MatrixFunction.RoundSignedByte or MatrixFunction.RoundShort or MatrixFunction.TruncateToInt32;
    public bool ConvertsComplex => Function is MatrixFunction.Conjugate or MatrixFunction.Polar or
        MatrixFunction.PhaseAngle or MatrixFunction.JoinComplex or MatrixFunction.ImaginaryPart or
        MatrixFunction.IsReal or MatrixFunction.AsComplex or MatrixFunction.AsPair or MatrixFunction.RoundComplexHalf;
    public int Projection { get; }
    public bool Upper { get; init; }
    public bool Right { get; init; }
    public bool Transpose { get; init; }
    public bool UnitDiagonal { get; init; }
    public bool CheckErrors { get; init; } = true;
    public bool Full { get; init; }
    public bool Hermitian { get; init; }
    public double? AbsoluteTolerance { get; init; }
    public double? RelativeTolerance { get; init; }
    public bool AbsoluteInput { get; init; }
    public bool RelativeInput { get; init; }
    public int Split { get; init; } = 2;
    public double Norm { get; init; } = 2;

    public MatrixRoutine(MatrixFunction function, int projection = 0) : base(OperationKind.LinearAlgebra)
    {
        if (!Enum.IsDefined(function) || projection < 0 ||
            projection > (function is MatrixFunction.SparseTile or MatrixFunction.SparseAbsTile ? 4 : 3))
            throw new InvalidDataException("Invalid matrix operation or projection.");
        Function = function;
        Projection = projection;
    }

    public override bool Accepts(int inputs) => Function switch
    {
        MatrixFunction.ScaledFloat8 or MatrixFunction.GroupedFloat8 => inputs == 4,
        MatrixFunction.MixedProduct => inputs is 3 or 4,
        MatrixFunction.MixedProductRelu or MatrixFunction.MixedProductSilu or MatrixFunction.WeightInt4Split => inputs == 4,
        MatrixFunction.ApplyTile or MatrixFunction.ApplyTileDense => inputs == 2,
        MatrixFunction.StructuredProduct or MatrixFunction.StructuredLinear => inputs is 3 or 4,
        MatrixFunction.PairedStructuredProduct => inputs == 2,
        MatrixFunction.DynamicInt4 => inputs is 3 or 4,
        MatrixFunction.WeightFp16 => inputs is 2 or 3,
        MatrixFunction.DynamicInt8 => inputs == 6,
        MatrixFunction.WrappedInt8 => inputs == 9,
        MatrixFunction.ReluCell or MatrixFunction.TanhCell or MatrixFunction.GruCell => inputs == 3,
        MatrixFunction.LstmCell => inputs == 4,
        MatrixFunction.JoinComplex or MatrixFunction.Polar or MatrixFunction.MatrixExpGradient => inputs == 2,
        MatrixFunction.ApplyHouseholder or MatrixFunction.LuSolve or MatrixFunction.LdlSolve or
            MatrixFunction.WeightInt8 or MatrixFunction.WeightInt4 => inputs == 3,
        MatrixFunction.TriangularSolve or MatrixFunction.Solve or MatrixFunction.HouseholderProduct or
            MatrixFunction.LuUnpack or MatrixFunction.CholeskySolve or MatrixFunction.TensorSolve or
            MatrixFunction.LinearCombination or MatrixFunction.IntegerProduct or MatrixFunction.LeastSquares => inputs == 2,
        MatrixFunction.Rank or MatrixFunction.PseudoInverse => inputs == 1 + (AbsoluteInput ? 1 : 0) + (RelativeInput ? 1 : 0),
        _ => inputs == 1
    };
}
