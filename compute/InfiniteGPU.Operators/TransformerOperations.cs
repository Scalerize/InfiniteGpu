using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Normalization without updates to running statistics. Layer normalization
/// can also return the mean and reciprocal standard deviation used by the affine result.</summary>
public sealed record Normalization : PortableOperation
{
    public long Axis { get; }
    public float Epsilon { get; }
    public bool HasBias { get; }
    public bool HasScale { get; }
    public int Projection { get; private init; }

    public Normalization Project(int port) => port switch
    {
        0 => Projection == 0 ? this : this with { Projection = 0 },
        1 or 2 when Kind == OperationKind.LayerNormalization => this with { Projection = port },
        1 when Kind == OperationKind.RMSNormalization => this with { Projection = port },
        _ => throw new InvalidDataException("Invalid normalization projection.")
    };

    public Normalization(OperationKind kind, long axis, float epsilon, bool hasBias, bool hasScale = true) : base(kind)
    {
        if (kind is not (OperationKind.LayerNormalization or OperationKind.RMSNormalization or OperationKind.BatchNormalization) ||
            !float.IsFinite(epsilon) || epsilon <= 0 || !hasScale && hasBias ||
            kind == OperationKind.BatchNormalization && (!hasBias || axis != 1) ||
            kind == OperationKind.RMSNormalization && hasBias)
            throw new InvalidDataException("Invalid normalization parameters.");
        (Axis, Epsilon, HasBias, HasScale) = (axis, epsilon, hasBias, hasScale);
    }

    public override bool Accepts(int inputs) =>
        inputs == (Kind == OperationKind.BatchNormalization ? 5 : HasBias ? 3 : HasScale ? 2 : 1);
}

/// <summary>Current-sample statistics with a scale and a bias per channel in [N,C,...].
/// Each instance-normalization group is one channel. No running buffers are read or changed.</summary>
public sealed record ChannelNormalization : PortableOperation
{
    public long? Groups { get; }
    public float Epsilon { get; }
    public int Projection { get; private init; }

    public ChannelNormalization Project(int port) => port switch
    {
        0 => Projection == 0 ? this : this with { Projection = 0 },
        1 or 2 when Groups.HasValue => this with { Projection = port },
        _ => throw new InvalidDataException("Invalid group normalization projection.")
    };

    public ChannelNormalization(OperationKind kind, long? groups, float epsilon) : base(kind)
    {
        if (kind is not (OperationKind.GroupNormalization or OperationKind.InstanceNormalization) ||
            (kind == OperationKind.GroupNormalization) != groups.HasValue || groups is <= 0 ||
            !float.IsFinite(epsilon) || epsilon <= 0)
            throw new InvalidDataException("Invalid channel normalization parameters.");
        (Groups, Epsilon) = (groups, epsilon);
    }

    public override bool Accepts(int inputs) => inputs == 3;
}

/// <summary>Scaled dot-product attention. K and V may share a head across a contiguous group of queries.
/// Past tensors, when supplied, follow the optional mask. Prefix padding is a property of the source schema.</summary>
public sealed record Attention : PortableOperation
{
    public bool Causal { get; }
    public float? Scale { get; }
    public float SoftCap { get; }
    public bool Masked { get; }
    public bool PadShortMask { get; }
    public bool HasPast { get; }
    public int? QueryHeads { get; }
    public int? KeyHeads { get; }
    public bool ReturnWeights { get; private init; }

    public Attention(bool causal = false, float? scale = null, bool masked = false,
        bool padShortMask = false, float softCap = 0, bool hasPast = false,
        int? queryHeads = null, int? keyHeads = null) : base(OperationKind.Attention)
    {
        if (scale is float value && (!float.IsFinite(value) || value <= 0) ||
            !float.IsFinite(softCap) || softCap < 0 || !masked && padShortMask ||
            queryHeads.HasValue != keyHeads.HasValue || queryHeads is <= 0 || keyHeads is <= 0 ||
            queryHeads.HasValue && queryHeads % keyHeads != 0)
            throw new InvalidDataException("Invalid attention parameters.");
        (Causal, Scale, SoftCap) = (causal, scale, softCap);
        (Masked, PadShortMask, HasPast) = (masked, padShortMask, hasPast);
        (QueryHeads, KeyHeads) = (queryHeads, keyHeads);
    }

    /// <summary>Project the post-softmax probabilities for explicit, uncached attention.</summary>
    public Attention Weights() => HasPast || QueryHeads != null || PadShortMask || SoftCap != 0
        ? throw new NotSupportedException("Unsupported attention probability projection.")
        : this with { ReturnWeights = true };

    public Attention Context() => ReturnWeights ? this with { ReturnWeights = false } : this;

    public override bool Accepts(int inputs) => inputs == 3 + (Masked ? 1 : 0) + (HasPast ? 2 : 0);
}

/// <summary>Shapes or axes resolved without evaluating any model tensor. No dynamic input may be discarded.</summary>
public sealed record ShapeTransform : PortableOperation
{
    public ImmutableArray<long> Parameters { get; }
    public ShapeTransform(OperationKind kind, ReadOnlySpan<long> parameters) : base(kind)
    {
        if (kind is not (OperationKind.Reshape or OperationKind.Squeeze or OperationKind.Unsqueeze or OperationKind.Expand)
            || parameters.Length > 32 || parameters.IsEmpty && kind == OperationKind.Unsqueeze)
            throw new InvalidDataException("Invalid shape transformation.");
        Parameters = [.. parameters];
    }
    public override bool Accepts(int inputs) => inputs == 1;
}

/// <summary>Indices are stored as dense Int64 values, never encoded through floating point.</summary>
public sealed record GatherOperation : PortableOperation
{
    public long Axis { get; }
    public GatherOperation(OperationKind kind, long axis) : base(kind)
    {
        if (kind is not (OperationKind.Gather or OperationKind.GatherElements))
            throw new InvalidDataException("Invalid indexing operation.");
        Axis = axis;
    }
    public override bool Accepts(int inputs) => inputs == 2;
}
