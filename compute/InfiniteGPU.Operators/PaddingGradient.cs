namespace InfiniteGPU.Compute.Operators;

/// <summary>Reverse of spatial reflect or edge padding. The first input is
/// the padded cotangent and the second supplies the original layout.</summary>
public sealed record PaddingGradient : PortableOperation
{
    public TensorPadding Padding { get; }
    public int SpatialRank { get; }

    public PaddingGradient(TensorPadding padding, int spatialRank) : base(OperationKind.PaddingGradient)
    {
        ArgumentNullException.ThrowIfNull(padding);
        int rank = padding.Pads.Length / 2;
        if (padding.Mode is not (BorderMode.Reflect or BorderMode.Edge) || spatialRank is < 1 or > 3 ||
            rank - spatialRank is not (1 or 2))
            throw new InvalidDataException("Expected spatial reflect or edge padding.");
        for (int i = 0; i < rank - spatialRank; ++i)
            if (padding.Pads[i] != 0 || padding.Pads[i + rank] != 0)
                throw new InvalidDataException("Padding cannot alter the batch or channel count.");
        Padding = padding;
        SpatialRank = spatialRank;
    }

    public override bool Accepts(int inputs) => inputs == 2;
}
