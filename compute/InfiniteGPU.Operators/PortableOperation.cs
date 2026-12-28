using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Source-independent semantics. Tensor identifiers belong to the enclosing graph.</summary>
public abstract record PortableOperation
{
    private protected PortableOperation(OperationKind kind) => Kind = kind;
    public OperationKind Kind { get; }
    public abstract bool Accepts(int inputs);
}

public sealed record TensorOperation : PortableOperation
{
    public int Arity { get; }
    public bool RequireEqualShapes { get; }

    public TensorOperation(OperationKind kind, bool requireEqualShapes = false) : base(kind)
    {
        if (requireEqualShapes && kind is not (OperationKind.Mean or OperationKind.Sum or OperationKind.Max or
            OperationKind.Min or OperationKind.Add or OperationKind.Sub or OperationKind.Mul or OperationKind.Div or
            OperationKind.Pow or OperationKind.PRelu or OperationKind.And or OperationKind.Or or OperationKind.Xor or
            OperationKind.Equal or OperationKind.Less or OperationKind.Greater))
            throw new ArgumentOutOfRangeException(nameof(requireEqualShapes));
        RequireEqualShapes = requireEqualShapes;
        Arity = kind switch
        {
            >= OperationKind.Abs and <= OperationKind.IsNaN or >= OperationKind.Rsqrt and <= OperationKind.Frac or
                >= OperationKind.Deg2Rad and <= OperationKind.ExpM1 => 1,
            OperationKind.BesselK0 or OperationKind.BesselK1 or OperationKind.ScaledBesselK0 or OperationKind.ScaledBesselK1 => 1,
            OperationKind.BesselI0 or OperationKind.BesselI1 or OperationKind.ScaledBesselI0 or OperationKind.ScaledBesselI1 => 1,
            OperationKind.InverseErf or OperationKind.NormalQuantile or OperationKind.Entropy => 1,
            OperationKind.Erfc or OperationKind.Erfcx or OperationKind.NormalCdf or OperationKind.LogNormalCdf => 1,
            OperationKind.Mean or OperationKind.Sum or OperationKind.Max or OperationKind.Min => -1,
            >= OperationKind.Add and <= OperationKind.Xor or OperationKind.MatMul or
                OperationKind.XLogY or OperationKind.XLog1PY or OperationKind.ExpandLike => 2,
            OperationKind.Where or OperationKind.Lerp or OperationKind.TensorClamp => 3,
            OperationKind.AddRelu => 2,
            OperationKind.Det or OperationKind.LogSigmoidBuffer => 1,
            OperationKind.PReluGradient or OperationKind.PReluSlopeGradient => 3,
            OperationKind.IsInf or OperationKind.IsFinite or OperationKind.GlobalAveragePool or OperationKind.GlobalMaxPool => 1,
            OperationKind.NotEqual => 2,
            >= OperationKind.LogAddExp and <= OperationKind.FMax => 2,
            OperationKind.Remainder or OperationKind.FloorDivide or OperationKind.TruncateDivide => 2,
            OperationKind.Mod or OperationKind.PRelu => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }
    public override bool Accepts(int inputs) => Arity == -1 ? inputs > 0 : inputs == Arity;
}

/// <summary>Natural log odds. An optional epsilon clips the probability to [epsilon, 1 - epsilon].</summary>
public sealed record LogOdds : PortableOperation
{
    public float? Epsilon { get; }
    public LogOdds(float? epsilon = null) : base(OperationKind.Logit)
    {
        if (epsilon is { } e && (!float.IsFinite(e) || e < 0 || e > .5f))
            throw new ArgumentOutOfRangeException(nameof(epsilon));
        Epsilon = epsilon;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

/// <summary>Test just one sign of infinity. The ordinary IsInf checks both.</summary>
public sealed record SignedInfinity(bool Positive) : PortableOperation(OperationKind.IsInf)
{
    public override bool Accepts(int inputs) => inputs == 1;
}

/// <summary>A comparison materialized as 0 or 1 in the input FP32 dtype.</summary>
public sealed record NumericMask : PortableOperation
{
    public OperationKind Predicate { get; }
    public NumericMask(OperationKind predicate) : base(OperationKind.NumericMask)
    {
        if (predicate is not (>= OperationKind.Equal and <= OperationKind.LessOrEqual or OperationKind.NotEqual))
            throw new ArgumentOutOfRangeException(nameof(predicate));
        Predicate = predicate;
    }

    public override bool Accepts(int inputs) => inputs == 2;
}

/// <summary>Elementwise a + (scale * b) * c or a + (scale * b) / c with multidirectional broadcasting.</summary>
public sealed record ScaledAddition : PortableOperation
{
    public float Scale { get; }
    /// <summary>A non-empty vector is a live fourth input. Each mapped lane reads its own coefficient.</summary>
    public int ScaleCount { get; }
    public int ScaleSlot { get; }

    public ScaledAddition(OperationKind kind, float scale = 1, int scaleSlot = 0, int scaleCount = 0) : base(kind)
    {
        if (kind is not (OperationKind.AddCMul or OperationKind.AddCDiv))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (!float.IsFinite(scale)) throw new ArgumentOutOfRangeException(nameof(scale));
        if (scaleCount is < 0 or > 64 || scaleCount > 0 && scale != 1)
            throw new ArgumentOutOfRangeException(nameof(scaleCount));
        if ((uint)scaleSlot >= (uint)Math.Max(1, scaleCount)) throw new ArgumentOutOfRangeException(nameof(scaleSlot));
        Scale = scale;
        ScaleCount = scaleCount;
        ScaleSlot = scaleSlot;
    }

    public override bool Accepts(int inputs) => inputs == (ScaleCount == 0 ? 3 : 4);
}

/// <summary>Scalar coefficients are part of the executable program, including nonstandard defaults.</summary>
public sealed record ActivationOperation : PortableOperation
{
    public float? Alpha { get; }
    public float? Beta { get; }

    public ActivationOperation(OperationKind kind, float? alpha = null, float? beta = null) : base(kind)
    {
        (float? First, float? Second) defaults = kind switch
        {
            OperationKind.Elu or OperationKind.Celu or OperationKind.ThresholdedRelu => (1f, (float?)null),
            OperationKind.LeakyRelu => (0.01f, null),
            OperationKind.HardSigmoid => (0.2f, 0.5f),
            OperationKind.Selu => (1.6732631921768188f, 1.0507010221481323f),
            OperationKind.Shrink => (0.5f, 0f),
            OperationKind.Softsign or OperationKind.HardSwish or OperationKind.Mish => ((float?)null, null),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        if (alpha.HasValue && (!defaults.First.HasValue || !float.IsFinite(alpha.Value)) ||
            beta.HasValue && (!defaults.Second.HasValue || !float.IsFinite(beta.Value)) ||
            kind == OperationKind.Celu && alpha == 0 || kind == OperationKind.Shrink && alpha < 0)
            throw new InvalidDataException("Invalid activation coefficients.");
        Alpha = alpha ?? defaults.First;
        Beta = beta ?? defaults.Second;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

public sealed record AxisOperation : PortableOperation
{
    public long Axis { get; }
    public AxisOperation(OperationKind kind, long axis) : base(kind)
    {
        if (kind is not (OperationKind.Softmax or OperationKind.LogSoftmax or OperationKind.Hardmax or
            OperationKind.SoftmaxGradient or OperationKind.LogSoftmaxGradient or
            OperationKind.Flatten or OperationKind.Concat or OperationKind.Stack))
            throw new ArgumentOutOfRangeException(nameof(kind));
        Axis = axis;
    }
    public bool IsSoftmaxGradient => Kind is OperationKind.SoftmaxGradient or OperationKind.LogSoftmaxGradient;

    public override bool Accepts(int inputs) => Kind is OperationKind.Concat or OperationKind.Stack ? inputs > 0 :
        inputs == (IsSoftmaxGradient ? 2 : 1);
}

public sealed record Reduction : PortableOperation
{
    public ImmutableArray<long> Axes { get; }
    public bool KeepDimensions { get; }

    public Reduction(OperationKind kind, ReadOnlySpan<long> axes, bool keepDimensions) : base(kind)
    {
        if (kind is < OperationKind.ReduceSum or > OperationKind.ReduceSumSquare)
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (axes.Length > 32) throw new InvalidDataException("Too many reduction axes.");
        Axes = [.. axes];
        KeepDimensions = keepDimensions;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

public sealed record Transpose : PortableOperation
{
    public ImmutableArray<long> Permutation { get; }
    public Transpose(ReadOnlySpan<long> permutation) : base(OperationKind.Transpose)
    {
        if (permutation.Length > 32) throw new InvalidDataException("Too many dimensions.");
        uint used = 0;
        foreach (long axis in permutation)
        {
            if ((ulong)axis >= (ulong)permutation.Length || (used & (1u << (int)axis)) != 0)
                throw new InvalidDataException("Expected a permutation.");
            used |= 1u << (int)axis;
        }
        Permutation = [.. permutation];
    }

    public override bool Accepts(int inputs) => inputs == 1;
}
