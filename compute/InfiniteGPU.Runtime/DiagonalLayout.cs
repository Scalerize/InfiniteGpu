using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Move the row and column axes to the front for one GatherND or ScatterND.
/// This shares one list of coordinates between all batches, regardless of axis order.</summary>
public sealed class DiagonalLayout
{
    public TensorSpec Output { get; }
    public TensorSpec Matrix { get; }
    public TensorSpec Line { get; }
    public int Length => (int)Line.Dimensions[^1];
    public ImmutableArray<int> MatrixOrder { get; }
    public bool PermuteMatrix => MatrixOrder[0] != 0 || MatrixOrder[1] != 1;
    public bool PermuteLine => Line.Dimensions.Length > 1;
    public long Workspace { get; }
    public long Work => (Workspace + Output.Bytes) / sizeof(float);

    public DiagonalLayout(MatrixDiagonal operation, TensorSpec[] operands)
    {
        if (!operation.Accepts(operands.Length) || operands.Any(t => t.Type != ScalarType.Float32)) throw Invalid();
        bool embedding = operation.Kind is OperationKind.DiagonalEmbedding or OperationKind.TraceGradient;
        bool reading = operation.Kind is OperationKind.Diagonal or OperationKind.Trace;
        var source = operands[0];
        if (operation.FlattenInput) source = new(ScalarType.Float32, [source.Bytes / sizeof(float)]);
        int rank = !embedding ? source.Dimensions.Length : operation.MatrixShape.IsEmpty
            ? source.Dimensions.Length + 1 : operation.MatrixShape.Length;
        if (rank is < 2 or > 32 || operation.Kind == OperationKind.Trace && rank != 2) throw Invalid();
        int row = Axis(operation.RowAxis), column = Axis(operation.ColumnAxis);
        if (row == column) throw Invalid();
        MatrixOrder = [row, column, .. Enumerable.Range(0, rank).Where(i => i != row && i != column)];
        if (!embedding) Matrix = source;
        else if (!operation.MatrixShape.IsEmpty) Matrix = new(ScalarType.Float32, operation.MatrixShape.AsSpan());
        else
        {
            long side = source.Dimensions[^1] + Math.Abs(operation.Offset);
            var dimensions = new long[rank];
            dimensions[row] = dimensions[column] = side;
            for (int i = 2; i < rank; ++i) dimensions[MatrixOrder[i]] = source.Dimensions[i - 2];
            Matrix = new(ScalarType.Float32, dimensions);
        }

        long length = Math.Min(Matrix.Dimensions[row] + Math.Min(operation.Offset, 0),
            Matrix.Dimensions[column] - Math.Max(operation.Offset, 0));
        if (length <= 0) throw Invalid();
        var line = new long[rank - 1];
        for (int i = 2; i < rank; i++) line[i - 2] = Matrix.Dimensions[MatrixOrder[i]];
        line[^1] = length;
        Line = new(ScalarType.Float32, line);
        if (operation.Kind == OperationKind.TraceGradient)
        {
            if (!source.Dimensions.IsEmpty) throw Invalid();
        }
        else if (!reading && !Line.Matches(embedding ? source : operands[^1])) throw Invalid();
        Output = operation.Kind == OperationKind.Trace ? new(ScalarType.Float32, []) : reading ? Line : Matrix;

        // Include coordinate and extent tensors, zero-filled destinations, permutations,
        // the diagonal for the sum and the expanded scalar for the trace gradient.
        Workspace = checked(2 * length * sizeof(long)
            + (operation.FlattenInput ? sizeof(long) + (long)source.Bytes : 0)
            + (embedding ? rank * sizeof(long) + (long)Matrix.Bytes : 0)
            + (PermuteMatrix ? (embedding || reading ? 1L : 2L) * Matrix.Bytes : 0)
            + (PermuteLine || operation.Kind is OperationKind.Trace or OperationKind.TraceGradient ? Line.Bytes : 0)
            + (operation.Kind == OperationKind.TraceGradient ? sizeof(long) : 0)
            + (operation.Kind == OperationKind.Trace ? (length + 1) * sizeof(double) : 0));

        int Axis(long value) => value < -rank || value >= rank ? throw Invalid() : (int)(value < 0 ? value + rank : value);
        static InvalidDataException Invalid() => new("Incompatible matrix diagonal axes, extent or update.");
    }
}
