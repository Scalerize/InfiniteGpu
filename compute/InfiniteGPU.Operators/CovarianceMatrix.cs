namespace InfiniteGPU.Compute.Operators;

/// <summary>Rows are variables and columns are observations. One variable yields a scalar.</summary>
public sealed record CovarianceMatrix : PortableOperation
{
    public int Correction { get; }
    public bool Correlation => Kind == OperationKind.Correlation;

    public CovarianceMatrix(OperationKind kind, long correction = 1) : base(kind)
    {
        if (kind is not (OperationKind.Covariance or OperationKind.Correlation) ||
            correction is < 0 or > 16777216 || Correlation && correction != 1)
            throw new InvalidDataException("Invalid covariance normalization.");
        Correction = (int)correction;
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public (int Variables, int Observations) Extent(ReadOnlySpan<long> shape)
    {
        if (shape.Length is not (1 or 2) || shape[^1] <= Correction || shape[^1] > 16777216 ||
            shape.Length == 2 && shape[0] is < 1 or > 4096)
            throw new InvalidDataException("Covariance requires a positive number of degrees of freedom.");
        return (shape.Length == 2 ? (int)shape[0] : 1, (int)shape[^1]);
    }

    public (long Workspace, long Work) Cost(ReadOnlySpan<long> shape)
    {
        var (variables, observations) = Extent(shape);
        long cells = (long)variables * observations;
        long matrix = (long)variables * variables;
        // A reshape, centering, transpose and product. For correlations include
        // diagonal coordinates, row scales and both normalizations.
        long workspace = 3 * cells + variables + 2 * matrix + 8;
        long work = 2L * matrix * observations + 3 * cells + matrix;
        if (Correlation)
        {
            workspace += 8L * variables + 5 * matrix + 4;
            work += 4L * variables + 6 * matrix;
        }
        return (workspace * sizeof(float), work);
    }
}
