namespace InfiniteGPU.Compute.Operators;

/// <summary>Inclusive prefix extrema use the rightmost matching value, including NaNs.</summary>
public sealed record CumulativeExtremum(long Axis, bool Minimum, bool Indices = false)
    : PortableOperation(OperationKind.CumulativeExtrema)
{
    public override bool Accepts(int inputs) => inputs == 1;

    public int Dimension(int rank)
    {
        long index = Axis < 0 ? Axis + rank : Axis;
        return index >= 0 && index < rank ? (int)index :
            throw new InvalidDataException("Invalid prefix axis.");
    }

    public bool Follows(CumulativeExtremum values) =>
        Indices && !values.Indices && Axis == values.Axis && Minimum == values.Minimum;
}
