namespace InfiniteGPU.Compute.Operators;

/// <summary>Sampling derivatives use the same normalized x,y,(z) coordinate
/// convention as the forward pass. dX and dGrid are independent projections.</summary>
public sealed record GridAdjoint : PortableOperation
{
    public GridSampling? Sampler { get; }
    public AffineGrid? Affine { get; }
    public bool Coordinates { get; }

    public GridAdjoint(GridSampling sampler, bool coordinates) : base(OperationKind.GridSampleGradient)
    {
        ArgumentNullException.ThrowIfNull(sampler);
        if (sampler.Interpolation == GridInterpolation.Cubic || sampler.Padding == GridPadding.Reflection)
            throw new NotSupportedException("Grid gradients require nearest or linear sampling, with zero or border padding.");
        (Sampler, Coordinates) = (sampler, coordinates);
    }

    public GridAdjoint(AffineGrid affine) : base(OperationKind.AffineGridGradient)
    {
        ArgumentNullException.ThrowIfNull(affine);
        Affine = affine;
    }

    public override bool Accepts(int inputs) => inputs == (Sampler == null ? 1 : 3);
}
