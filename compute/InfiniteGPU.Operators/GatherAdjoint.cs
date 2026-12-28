using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Dense derivative of a table lookup, axis selection or element gather.
/// Repeated positions are summed. The indices are a separate, non-differentiable operand.</summary>
public sealed record GatherAdjoint : PortableOperation
{
    public long Axis { get; }
    public ImmutableArray<long> SourceShape { get; }
    public bool Embedding { get; }
    public long PaddingIndex { get; }
    public bool ScaleByFrequency { get; }
    public int Indices => Kind == OperationKind.GatherElementsGradient ? 2 : 1;

    private GatherAdjoint(OperationKind kind, long axis, ReadOnlySpan<long> shape, bool embedding = false,
        long paddingIndex = -1, bool scaleByFrequency = false) : base(kind)
    {
        if (shape.Length > 32 || kind == OperationKind.GatherGradient && shape.IsEmpty ||
            embedding && (paddingIndex < -1 || paddingIndex >= shape[0]))
            throw new InvalidDataException("Invalid lookup gradient dimensions or padding.");
        Axis = axis;
        SourceShape = [.. shape];
        Embedding = embedding;
        PaddingIndex = paddingIndex;
        ScaleByFrequency = scaleByFrequency;
    }

    public static GatherAdjoint Table(long rows, long width, long paddingIndex = -1, bool scaleByFrequency = false) =>
        new(OperationKind.GatherGradient, 0, [rows, width], true, paddingIndex, scaleByFrequency);

    public static GatherAdjoint Select(long axis, ReadOnlySpan<long> sourceShape) =>
        new(OperationKind.GatherGradient, axis, sourceShape);

    public static GatherAdjoint Elements(long axis) => new(OperationKind.GatherElementsGradient, axis, []);

    public override bool Accepts(int inputs) => inputs == Indices + 1;

    public int Dimension(int rank)
    {
        if (Axis < -rank || Axis >= rank) throw new InvalidDataException("Invalid lookup gradient axis.");
        return (int)(Axis < 0 ? Axis + rank : Axis);
    }
}
