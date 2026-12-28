namespace InfiniteGPU.Compute.Operators;

/// <summary>Affine group normalization derivative using the saved statistics.
/// The bias gradient is a reduction of the upstream gradient, independent of the bias.</summary>
public sealed record GroupNormAdjoint : PortableOperation
{
    public long Groups { get; }
    public int Projection { get; }

    public GroupNormAdjoint(long groups, int projection = 0) : base(OperationKind.GroupNormalizationGradient)
    {
        if (groups < 1 || (uint)projection > 2)
            throw new InvalidDataException("Invalid group normalization derivative.");
        Groups = groups;
        Projection = projection;
    }

    public override bool Accepts(int inputs) => inputs == 5;
}
