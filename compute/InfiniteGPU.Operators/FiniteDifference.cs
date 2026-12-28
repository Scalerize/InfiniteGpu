namespace InfiniteGPU.Compute.Operators;

/// <summary>One axis of the numerical derivative. A second tensor carries nonuniform sample positions.</summary>
public sealed record FiniteDifference : PortableOperation
{
    public int Axis { get; }
    public int EdgeOrder { get; }
    public float? Spacing { get; }
    public bool Coordinates => !Spacing.HasValue;

    public FiniteDifference(int axis, int edgeOrder = 1, float? spacing = 1) : base(OperationKind.FiniteDifference)
    {
        if (axis is < 0 or >= 32 || edgeOrder is not (1 or 2))
            throw new InvalidDataException("A derivative needs an axis and a first- or second-order edge formula.");
        if (spacing is { } h && (!float.IsFinite(h) || h == 0))
            throw new InvalidDataException("Uniform sample spacing must be finite and nonzero.");
        Axis = axis;
        EdgeOrder = edgeOrder;
        Spacing = spacing;
    }

    public override bool Accepts(int inputs) => inputs == (Coordinates ? 2 : 1);

    public int Length(ReadOnlySpan<long> shape)
    {
        if (Axis >= shape.Length || shape[Axis] <= EdgeOrder || shape[Axis] > 65536)
            throw new InvalidDataException("The selected axis cannot use the requested finite difference stencil.");
        return (int)shape[Axis];
    }

    public long Workspace(int bytes, int rank, int length) =>
        // The general nonuniform case uses three gathers on data and three on coordinates,
        // two edge masks and a broadcast shape. Charge every unfused intermediate.
        (long)bytes * (Coordinates ? 26 : 15) + length * (3L * sizeof(long) + 2) + rank * sizeof(long) + 3 * sizeof(float);
}
