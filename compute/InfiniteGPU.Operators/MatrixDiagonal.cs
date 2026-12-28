using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Extract, sum, replace or embed a diagonal of an FP32 matrix or matrix batch.
/// Embedding can specify the exact rectangular shape for a backward projection.</summary>
public sealed record MatrixDiagonal : PortableOperation
{
    public long Offset { get; }
    public long RowAxis { get; }
    public long ColumnAxis { get; }
    public ImmutableArray<long> MatrixShape { get; }
    public bool FlattenInput { get; }

    public MatrixDiagonal(OperationKind kind, long offset = 0, long rowAxis = -2, long columnAxis = -1,
        ReadOnlySpan<long> matrixShape = default, bool flattenInput = false) : base(kind)
    {
        if (kind is not (OperationKind.Diagonal or OperationKind.DiagonalEmbedding or
                OperationKind.DiagonalScatter or OperationKind.Trace or OperationKind.TraceGradient) ||
            offset is < -int.MaxValue or > int.MaxValue ||
            kind is OperationKind.Trace or OperationKind.TraceGradient &&
                (offset != 0 || rowAxis != -2 || columnAxis != -1) ||
            kind == OperationKind.TraceGradient && matrixShape.Length != 2 ||
            flattenInput && (kind != OperationKind.DiagonalEmbedding || !matrixShape.IsEmpty ||
                rowAxis != -2 || columnAxis != -1) ||
            !matrixShape.IsEmpty && (matrixShape.Length is < 2 or > 32 ||
                kind is not (OperationKind.TraceGradient or OperationKind.DiagonalEmbedding)))
            throw new InvalidDataException("Invalid matrix diagonal parameters.");
        Offset = offset;
        RowAxis = rowAxis;
        ColumnAxis = columnAxis;
        MatrixShape = [.. matrixShape];
        FlattenInput = flattenInput;
    }

    public override bool Accepts(int inputs) => inputs == (Kind == OperationKind.DiagonalScatter ? 2 : 1);
}
