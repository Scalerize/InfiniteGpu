using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Shape-bounded scans, finite differences and indexed operators. A result never depends
/// on how many elements match a predicate, so allocation is independent of the payload.</summary>
public sealed record TensorSeries : PortableOperation
{
    public long Axis { get; }
    public long Count { get; }
    public long Fill { get; }
    public float Scale { get; }
    public bool Variant { get; }
    public ImmutableArray<long> Dimensions { get; }

    public static bool Supports(OperationKind kind) =>
        kind is >= OperationKind.LogCumSumExp and <= OperationKind.ValueSelectionGradient or
            OperationKind.ReduceXor;

    public TensorSeries(OperationKind kind, long axis = -1, long count = 1, long fill = -1,
        float scale = 1, bool variant = false, ReadOnlySpan<long> dimensions = default) : base(kind)
    {
        if (!Supports(kind) || axis is < -32 or > 31 || dimensions.Length > 32 ||
            axis != -1 && kind is not (OperationKind.LogCumSumExp or OperationKind.CumProdGradient or
                OperationKind.Trapezoid or OperationKind.CumTrapezoid or OperationKind.Difference or
                OperationKind.ValueSelectionGradient) ||
            count is < 1 or > int.MaxValue ||
            count != 1 && kind != OperationKind.NonZeroStatic && (kind != OperationKind.Difference || count > 16) ||
            fill != -1 && kind != OperationKind.NonZeroStatic ||
            !float.IsFinite(scale) || scale != 1 && (kind != OperationKind.MaskScale &&
                (variant || kind is not (OperationKind.Trapezoid or OperationKind.CumTrapezoid))) ||
            variant && kind is not (OperationKind.Trapezoid or OperationKind.CumTrapezoid or
                OperationKind.PutFlat or OperationKind.ValueSelectionGradient or OperationKind.MaskScale or
                OperationKind.MaskedScatter or OperationKind.ReduceXor) ||
            !dimensions.IsEmpty && kind is not (OperationKind.CountNonZero or OperationKind.ReduceXor or OperationKind.SumToSize or
                OperationKind.MaskedScatterGradient or OperationKind.ValueSelectionGradient))
            throw new InvalidDataException("Invalid bounded series parameters.");
        Axis = axis;
        Count = count;
        Fill = fill;
        Scale = scale;
        Variant = variant;
        Dimensions = [.. dimensions];
    }

    public override bool Accepts(int inputs) => inputs == (Kind switch
    {
        OperationKind.CumProdGradient or OperationKind.PutFlat or OperationKind.MaskedScatter => 3,
        OperationKind.Trapezoid or OperationKind.CumTrapezoid => Variant ? 2 : 1,
        OperationKind.TakeFlat or OperationKind.MaskedScatterGradient or OperationKind.MaskScale or
            OperationKind.ValueSelectionGradient => 2,
        _ => 1
    });
}
