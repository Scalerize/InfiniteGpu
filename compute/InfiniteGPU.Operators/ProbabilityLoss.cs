namespace InfiniteGPU.Compute.Operators;

/// <summary>Binary cross entropy of probabilities, distinct from the fused logits form.
/// The explicit gradient consumes the upstream cotangent before the two probabilities.</summary>
public sealed record ProbabilityLoss : PortableOperation
{
    public LossReduction Reduction { get; }
    public bool Weighted { get; }
    public bool Gradient => Kind == OperationKind.BinaryProbabilityGradient;
    public static bool Supports(OperationKind kind) =>
        kind is OperationKind.BinaryProbabilityLoss or OperationKind.BinaryProbabilityGradient;

    public ProbabilityLoss(OperationKind kind, LossReduction reduction, bool weighted = false) : base(kind)
    {
        if (!Supports(kind) || !Enum.IsDefined(reduction)) throw new InvalidDataException("Invalid probability loss.");
        Reduction = reduction;
        Weighted = weighted;
    }

    public override bool Accepts(int inputs) => inputs == (Gradient ? 3 : 2) + (Weighted ? 1 : 0);
}
