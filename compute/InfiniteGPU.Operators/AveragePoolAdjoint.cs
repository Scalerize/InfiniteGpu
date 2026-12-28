namespace InfiniteGPU.Compute.Operators;

/// <summary>Distribute average-pool cotangents over their original spatial windows.</summary>
public sealed record AveragePoolAdjoint : PortableOperation
{
    public Pooling? Windows { get; }
    public int SpatialRank { get; }
    public bool Global => Windows == null;
    public bool ExcludePadding => Windows is { IncludePad: false } pool &&
        pool.Axes.Any(axis => axis.Before != 0 || axis.After != 0);

    public AveragePoolAdjoint(int spatialRank, Pooling? windows = null) : base(OperationKind.AveragePoolGradient)
    {
        if (spatialRank is not (2 or 3) || windows != null &&
            (windows.Kind != OperationKind.AveragePool || windows.Axes.Length != spatialRank ||
             windows.Axes.Any(a => a.Dilation != 1)))
            throw new InvalidDataException("A verified average pooling derivative requires a matrix or volume.");
        SpatialRank = spatialRank;
        Windows = windows;
    }

    public override bool Accepts(int inputs) => inputs == 2;
}
