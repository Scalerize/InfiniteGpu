namespace InfiniteGPU.Compute.Operators;

/// <summary>One of six pure results of the moving min/max observer. Statistics are explicit
/// inputs and outputs, never writable state inside a captured module.</summary>
public sealed record MovingQuantization : PortableOperation
{
    public float AveragingConstant { get; }
    public int Minimum { get; }
    public int Maximum { get; }
    public int Axis { get; }
    public bool PerRow { get; }
    public bool Symmetric { get; }
    public int Projection { get; }

    public MovingQuantization(float averagingConstant, int minimum, int maximum, int axis,
        bool perRow, bool symmetric, int projection) : base(OperationKind.FakeQuantize)
    {
        if (!float.IsFinite(averagingConstant) || averagingConstant is < 0 or > 1 ||
            minimum is < short.MinValue or > 0 || maximum is < 0 or > ushort.MaxValue || maximum - minimum < 2 ||
            axis is < 0 or >= 8 || perRow && axis != 0 || projection is < 0 or > 5)
            throw new InvalidDataException("Invalid affine observer parameters.");
        AveragingConstant = averagingConstant;
        Minimum = minimum;
        Maximum = maximum;
        Axis = axis;
        PerRow = perRow;
        Symmetric = symmetric;
        Projection = projection;
    }

    public override bool Accepts(int inputs) => inputs == 7;
}
