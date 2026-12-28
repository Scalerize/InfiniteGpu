namespace InfiniteGPU.Compute.Operators;

public enum SegmentMethod { Sum, Mean, Product, Minimum, Maximum }

/// <summary>Reduce consecutive spans, or propagate their cotangents, using explicit Int64 lengths.</summary>
public sealed record SegmentReduction : PortableOperation
{
    public SegmentMethod Method { get; }
    public int Axis { get; }
    public float? Initial { get; }
    public bool Gradient => Kind == OperationKind.SegmentGradient;

    public SegmentReduction(SegmentMethod method, int axis = 0, float? initial = null, bool gradient = false)
        : base(gradient ? OperationKind.SegmentGradient : OperationKind.SegmentReduction)
    {
        if (!Enum.IsDefined(method) || axis is < -32 or > 31 || initial.HasValue && !float.IsFinite(initial.Value))
            throw new InvalidDataException("Invalid segment reduction options.");
        Method = method;
        Axis = axis;
        Initial = initial;
    }

    public override bool Accepts(int inputs) => inputs == (Gradient ? 4 : 2);
}

/// <summary>Rescale only the embedding rows identified by the index tensor, once per distinct row.</summary>
public sealed record EmbeddingRenorm : PortableOperation
{
    public double MaxNorm { get; }

    public EmbeddingRenorm(double maxNorm) : base(OperationKind.EmbeddingRenorm)
    {
        if (!double.IsFinite(maxNorm) || maxNorm < 0)
            throw new InvalidDataException("Invalid embedding norm limit.");
        MaxNorm = maxNorm;
    }

    public override bool Accepts(int inputs) => inputs == 2;
}
