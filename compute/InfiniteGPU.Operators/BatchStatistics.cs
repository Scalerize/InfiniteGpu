namespace InfiniteGPU.Compute.Operators;

/// <summary>Batch statistics over every dimension except the channel.
/// A functional training call returns updated running statistics as separate
/// outputs. A backward call consumes the saved mean and inverse standard
/// deviation of that same training batch.</summary>
public sealed record BatchStatistics : PortableOperation
{
    public bool Backward => Kind == OperationKind.BatchNormalizationGradient;
    public int Projection { get; }
    public float Epsilon { get; }
    public float? Momentum { get; }

    public BatchStatistics(bool backward, int projection, float epsilon, float? momentum = null)
        : base(backward ? OperationKind.BatchNormalizationGradient : OperationKind.BatchNormalization)
    {
        if ((uint)projection > (momentum.HasValue ? 4u : 2u) || !float.IsFinite(epsilon) || epsilon <= 0 ||
            momentum is float rate && (backward || !float.IsFinite(rate) || rate is < 0f or > 1f))
            throw new InvalidDataException("Invalid batch statistics parameters.");
        (Projection, Epsilon) = (projection, epsilon);
        Momentum = momentum;
    }

    public override bool Accepts(int inputs) => inputs == (Backward || Momentum.HasValue ? 5 : 3);
    public bool Follows(BatchStatistics previous) => Projection > previous.Projection && Kind == previous.Kind &&
        Epsilon == previous.Epsilon && Momentum == previous.Momentum;
}
