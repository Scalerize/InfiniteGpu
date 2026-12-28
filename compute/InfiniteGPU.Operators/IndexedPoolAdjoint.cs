namespace InfiniteGPU.Compute.Operators;

/// <summary>Scatter a gradient to saved max-pool positions or recompute them from a 2D source.</summary>
public sealed record IndexedPoolAdjoint : PortableOperation
{
    public IndexedPooling Positions { get; }

    public IndexedPoolAdjoint(IndexedPooling positions) : base(OperationKind.IndexedMaxPoolGradient)
    {
        if (positions is not { Indices: true, SpatialRank: 2 or 3 })
            throw new InvalidDataException("A max-pool adjoint requires 2D or 3D pooling coordinates.");
        Positions = positions;
    }

    public override bool Accepts(int inputs) => inputs == 3 ||
        inputs == 2 && Positions is { SpatialRank: 2, Windows: not null };
}
