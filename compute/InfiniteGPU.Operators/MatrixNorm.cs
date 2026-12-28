namespace InfiniteGPU.Compute.Operators;

/// <summary>Maximum or minimum absolute column sum over two ordered matrix axes.</summary>
public sealed record ColumnNorm(long Rows, long Columns, bool Minimum, bool KeepDimensions)
    : PortableOperation(OperationKind.ColumnNorm)
{
    public override bool Accepts(int inputs) => inputs == 1;
}

/// <summary>Sum of all singular values on two distinct axes.</summary>
public sealed record NuclearNorm(long Rows, long Columns, bool KeepDimensions)
    : PortableOperation(OperationKind.LinearAlgebra)
{
    public override bool Accepts(int inputs) => inputs == 1;
}

/// <summary>Cap each L2 length over all dimensions except the requested slice axis.</summary>
public sealed record SliceRenorm : PortableOperation
{
    public long Axis { get; }
    public float Maximum { get; }

    public SliceRenorm(long axis, float maximum) : base(OperationKind.SliceRenorm)
    {
        if (!float.IsFinite(maximum) || maximum < 0)
            throw new InvalidDataException("A renormalization limit must be finite and nonnegative.");
        Axis = axis;
        Maximum = maximum;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}
