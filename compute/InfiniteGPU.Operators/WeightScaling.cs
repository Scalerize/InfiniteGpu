namespace InfiniteGPU.Compute.Operators;

/// <summary>Scale each slice of a weight by its gain divided by its length.
/// The two ports expose (weight, length), or the derivatives (dV, dG).
/// Backward consumes dW, V, G and the exact saved length from forward.</summary>
public sealed record WeightScaling : PortableOperation
{
    public long Axis { get; }
    public int Projection { get; }
    public bool Reverse => Kind == OperationKind.WeightNormalizationGradient;

    public WeightScaling(long axis, int projection = 0, bool reverse = false)
        : base(reverse ? OperationKind.WeightNormalizationGradient : OperationKind.WeightNormalization)
    {
        if ((ulong)axis >= 32 || (uint)projection > 1)
            throw new InvalidDataException("Invalid weight normalization axis or output.");
        Axis = axis;
        Projection = projection;
    }

    public override bool Accepts(int inputs) => inputs == (Reverse ? 4 : 2);
}
