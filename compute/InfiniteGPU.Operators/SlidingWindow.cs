using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Extract fixed-stride windows along one axis. In reverse, write them into
/// the original extent and sum overlapping samples. The window axis is always last.</summary>
public sealed record SlidingWindow : PortableOperation
{
    public long Axis { get; }
    public int Size { get; }
    public int Step { get; }
    public ImmutableArray<long> OriginalShape { get; }
    public bool Reverse => Kind == OperationKind.WindowGradient;

    public SlidingWindow(long axis, long size, long step, ReadOnlySpan<long> originalShape = default)
        : base(originalShape.IsEmpty ? OperationKind.SlidingWindow : OperationKind.WindowGradient)
    {
        if (size is < 1 or > int.MaxValue || step is < 1 or > int.MaxValue || originalShape.Length > 31)
            throw new InvalidDataException("A sliding window requires a positive size and stride.");
        Axis = axis;
        Size = (int)size;
        Step = (int)step;
        OriginalShape = [.. originalShape];
    }

    public override bool Accepts(int inputs) => inputs == 1;
}
