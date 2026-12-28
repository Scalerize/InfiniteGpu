using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Scale by a channel neighbourhood, keeping the declared width even at the edges.</summary>
public sealed record LocalResponseNormalization : PortableOperation
{
    public long Size { get; }
    public float Alpha { get; }
    public float Beta { get; }
    public float Bias { get; }

    public LocalResponseNormalization(long size, float alpha = 1e-4f, float beta = .75f, float bias = 1)
        : base(OperationKind.LRN)
    {
        if (size is < 1 or > int.MaxValue || (size & 1) == 0 || !float.IsFinite(alpha) || alpha < 0 ||
            !float.IsFinite(beta) || beta < 0 || !float.IsFinite(bias) || bias <= 0)
            throw new InvalidDataException("Invalid local response normalization.");
        Size = size;
        Alpha = alpha;
        Beta = beta;
        Bias = bias;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

/// <summary>Scale each vector by its L1 or L2 norm. An all-zero vector remains zero.</summary>
public sealed record LpNormalization : PortableOperation
{
    public long Axis { get; }
    public long Order { get; }

    public LpNormalization(long axis = -1, long order = 2) : base(OperationKind.LpNormalization)
    {
        if (axis is < -32 or > 31 || order is not (1 or 2))
            throw new InvalidDataException("Invalid vector normalization.");
        Axis = axis;
        Order = order;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

/// <summary>Normalize across explicit dimensions. Epsilon is added after the square root.</summary>
public sealed record MeanVarianceNormalization : PortableOperation
{
    public ImmutableArray<long> Axes { get; }

    public MeanVarianceNormalization(ReadOnlySpan<long> axes) : base(OperationKind.MeanVarianceNormalization)
    {
        if (axes.Length is < 1 or > 32) throw new InvalidDataException("Invalid number of normalization axes.");
        Axes = ImmutableArray.Create(axes);
    }

    public bool SupportsRank(int rank)
    {
        if (rank is < 1 or > 32 || rank < Axes.Length) return false;
        uint used = 0;
        foreach (long axis in Axes)
        {
            if (axis < -rank || axis >= rank) return false;
            uint flag = 1u << (int)(axis < 0 ? axis + rank : axis);
            if ((flag & used) != 0) return false;
            used |= flag;
        }
        return true;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

public sealed record GlobalLpPooling : PortableOperation
{
    public long Order { get; }

    public GlobalLpPooling(long order = 2) : base(OperationKind.GlobalLpPool)
    {
        Order = LpPooling.ValidateOrder(order);
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

public sealed record LpPooling : SpatialPooling
{
    public long Order { get; }

    public LpPooling(ReadOnlySpan<long> kernel, ReadOnlySpan<long> strides, ReadOnlySpan<long> padding,
        ReadOnlySpan<long> dilations, long order = 2)
        : base(OperationKind.LpPool, kernel, strides, padding, dilations)
    {
        Order = ValidateOrder(order);
    }

    internal static long ValidateOrder(long order) => order is >= 1 and <= 8
        ? order : throw new InvalidDataException("Unsupported Lp pooling order.");
}
