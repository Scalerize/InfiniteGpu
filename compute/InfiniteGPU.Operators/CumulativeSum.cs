namespace InfiniteGPU.Compute.Operators;

/// <summary>Ordered prefix or suffix scan. Wide accumulation rounds only the visible elements to FP32.</summary>
public abstract record CumulativeScan : PortableOperation
{
    public long Axis { get; }
    public bool Exclusive { get; }
    public bool Reverse { get; }
    public bool Wide { get; }

    private protected CumulativeScan(OperationKind kind, long axis, bool exclusive, bool reverse, bool wide)
        : base(kind)
    {
        if (axis is < -32 or >= 32) throw new InvalidDataException("Invalid cumulative axis.");
        Axis = axis;
        Exclusive = exclusive;
        Reverse = reverse;
        Wide = wide;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

public sealed record CumulativeSum : CumulativeScan
{
    public CumulativeSum(long axis, bool exclusive = false, bool reverse = false, bool wide = false)
        : base(OperationKind.CumSum, axis, exclusive, reverse, wide) { }
}

public sealed record CumulativeProduct : CumulativeScan
{
    // One static split and at most one multiplication per position. Larger axes stay
    // with an implementation that supports a native scan.
    public const int MaximumLength = 1024;

    public CumulativeProduct(long axis, bool exclusive = false, bool reverse = false, bool wide = false)
        : base(OperationKind.CumProd, axis, exclusive, reverse, wide) { }

    public int Length(ReadOnlySpan<long> shape)
    {
        if (Axis < -shape.Length || Axis >= shape.Length) throw new InvalidDataException("Invalid product axis.");
        long n = shape[(int)(Axis < 0 ? Axis + shape.Length : Axis)];
        return n is >= 1 and <= MaximumLength ? (int)n :
            throw new NotSupportedException("The product axis exceeds the static expansion limit.");
    }

    public long Workspace(ReadOnlySpan<long> shape, int bytes)
    {
        long n = Length(shape);
        long total = Wide ? 2L * bytes : bytes;
        // Split slices, partial products, optional cast source and concatenated result.
        return checked(2 * total + (Wide ? 2 * total : 0) +
            (Exclusive ? total / n + sizeof(long) * (shape.Length + 1) : 0));
    }
}
