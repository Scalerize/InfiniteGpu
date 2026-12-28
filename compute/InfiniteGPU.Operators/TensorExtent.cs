namespace InfiniteGPU.Compute.Operators;

/// <summary>Produces a vector of axis lengths or a scalar element count. Values are signed 64-bit integers.</summary>
public sealed record TensorExtent : PortableOperation
{
    public long Start { get; }
    public long End { get; }

    public TensorExtent(OperationKind kind, long start = 0, long end = long.MaxValue) : base(kind)
    {
        if (kind is not (OperationKind.Shape or OperationKind.Size) ||
            kind == OperationKind.Size && (start != 0 || end != long.MaxValue))
            throw new ArgumentException("Only a shape vector accepts axis bounds.");
        Start = start;
        End = end;
    }

    public (int Start, int Length) Slice(int rank)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rank);
        int Axis(long value) => (int)Math.Clamp(value < 0 ? value + rank : value, 0, rank);
        int first = Axis(Start);
        return (first, Math.Max(Axis(End) - first, 0));
    }

    public override bool Accepts(int inputs) => inputs == 1;
}
