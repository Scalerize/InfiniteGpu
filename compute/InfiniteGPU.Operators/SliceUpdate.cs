using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>A positive-stride scatter to a bounded, statically known slice.
/// The adjoint of a slice has an implicit zero base instead of an input tensor.</summary>
public sealed record SliceUpdate : PortableOperation
{
    public SliceOperation Selection { get; }
    public ImmutableArray<long> Dimensions { get; }
    public bool ZeroBase => Kind == OperationKind.SliceGradient;

    public SliceUpdate(SliceOperation selection, ReadOnlySpan<long> dimensions, bool zeroBase)
        : base(zeroBase ? OperationKind.SliceGradient : OperationKind.SliceScatter)
    {
        if (selection.Axes.Length != 1 || selection.Steps[0] <= 0 ||
            dimensions.Length != selection.Rank || dimensions.ContainsAnyExceptInRange(1L, int.MaxValue))
            throw new InvalidDataException("A slice update requires a single positive-stride axis.");
        Selection = selection;
        Dimensions = [.. dimensions];
    }

    public override bool Accepts(int inputs) => inputs == (ZeroBase ? 1 : 2);
}
