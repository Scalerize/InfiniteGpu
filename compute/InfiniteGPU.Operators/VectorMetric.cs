namespace InfiniteGPU.Compute.Operators;

/// <summary>FP32 Euclidean distances, their direct matrix derivatives, and cosine similarity.
/// The explicit-difference and augmented-product paths are distinct because cancellation differs.</summary>
public sealed record VectorMetric : PortableOperation
{
    public long Axis { get; }
    public float Epsilon { get; }
    public bool KeepDimensions { get; }
    public bool UseProduct { get; }
    public bool Condensed => Kind is OperationKind.CondensedDistance or OperationKind.CondensedDistanceGradient;
    public bool Reverse => Kind is OperationKind.DistanceMatrixGradient or OperationKind.CondensedDistanceGradient;
    public bool Matrix => Kind is OperationKind.DistanceMatrix or OperationKind.DistanceMatrixGradient;

    public static bool Supports(OperationKind kind) => kind is OperationKind.EuclideanDistance or
        OperationKind.PairwiseDistance or OperationKind.CosineSimilarity or OperationKind.DistanceMatrix or
        OperationKind.CondensedDistance or OperationKind.DistanceMatrixGradient or OperationKind.CondensedDistanceGradient;

    public VectorMetric(OperationKind kind, long axis = -1, float epsilon = 0, bool keepDimensions = false,
        bool useProduct = false) : base(kind)
    {
        if (!Supports(kind) || !float.IsFinite(epsilon) || kind == OperationKind.CosineSimilarity && epsilon <= 0 ||
            kind != OperationKind.DistanceMatrix && useProduct ||
            kind != OperationKind.PairwiseDistance && keepDimensions ||
            kind != OperationKind.CosineSimilarity && axis != -1 ||
            kind is not (OperationKind.PairwiseDistance or OperationKind.CosineSimilarity) && epsilon != 0)
            throw new InvalidDataException("Invalid metric attributes.");
        (Axis, Epsilon, KeepDimensions) = (axis, epsilon, keepDimensions);
        UseProduct = useProduct;
    }

    public override bool Accepts(int inputs) => inputs == (Condensed ? 1 : 2) + (Reverse ? 2 : 0);
}
