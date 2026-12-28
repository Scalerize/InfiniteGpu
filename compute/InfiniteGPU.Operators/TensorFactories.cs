using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>A dense tensor created with an immutable shape and an exactly typed scalar.</summary>
public sealed record DenseFill : PortableOperation
{
    public ImmutableArray<long> Dimensions { get; }
    public ScalarType Type { get; }
    public float Floating { get; }
    public long Integer { get; }

    public DenseFill(ReadOnlySpan<long> dimensions, float value)
        : this(dimensions, ScalarType.Float32)
    {
        if (!float.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        Floating = value;
    }

    public DenseFill(ReadOnlySpan<long> dimensions, long value)
        : this(dimensions, ScalarType.Int64) => Integer = value;

    public DenseFill(ReadOnlySpan<long> dimensions, bool value)
        : this(dimensions, ScalarType.Bool) => Integer = value ? 1 : 0;

    private DenseFill(ReadOnlySpan<long> dimensions, ScalarType type)
        : base(OperationKind.ConstantOfShape)
    {
        if (dimensions.Length > 32) throw new ArgumentOutOfRangeException(nameof(dimensions));
        foreach (long axis in dimensions)
            if (axis is < 1 or > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(dimensions));
        Type = type;
        Dimensions = [.. dimensions];
    }

    // One anchor supplies shape, tensor options or a scalar literal at binding time.
    // The operator never reads untrusted data to decide the allocation size.
    public override bool Accepts(int inputs) => inputs == 1;
}

public sealed record IdentityMatrix : PortableOperation
{
    public long Offset { get; }
    public ScalarType? Type { get; }
    public (int Rows, int Columns)? Size { get; }

    public IdentityMatrix(int rows, int columns, ScalarType type) : this(0, type)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(columns);
        Size = (rows, columns);
    }

    public IdentityMatrix(long offset = 0, ScalarType? type = null) : base(OperationKind.EyeLike)
    {
        if (type is not (null or ScalarType.Float32 or ScalarType.Int64))
            throw new ArgumentOutOfRangeException(nameof(type));
        if (offset is < -int.MaxValue or > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(offset));
        Type = type;
        Offset = offset;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

public sealed record AxisRange(long Axis) : PortableOperation(OperationKind.AxisRange)
{
    public override bool Accepts(int inputs) => inputs == 1;
}

// Older ONNX revisions ignore negatives. Starting at revision 11, -1 selects
// the last category. Strict labels are checked before submission by their adapter.
public enum LabelPolicy { Strict, IgnoreNegative, WrapNegative }

public sealed record CategoryIndicator : PortableOperation
{
    public int Depth { get; }
    public long Axis { get; }
    public LabelPolicy Policy { get; }

    public CategoryIndicator(long depth, long axis = -1, LabelPolicy policy = LabelPolicy.Strict)
        : base(OperationKind.OneHot)
    {
        if (depth is < 1 or > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(depth));
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        Depth = (int)depth;
        Axis = axis;
        Policy = policy;
    }

    // Strict encoding always produces int64 zero/one values. Other policies receive
    // a separate two-element tensor containing off and on values.
    public override bool Accepts(int inputs) => inputs == (Policy == LabelPolicy.Strict ? 1 : 2);
}
