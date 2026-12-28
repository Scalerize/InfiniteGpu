using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Wrap each selected axis independently, or wrap the entire row-major buffer.</summary>
public sealed record TensorRoll : PortableOperation
{
    public ImmutableArray<long> Shifts { get; }
    public ImmutableArray<long> Axes { get; }

    public TensorRoll(ReadOnlySpan<long> shifts, ReadOnlySpan<long> axes) : base(OperationKind.Roll)
    {
        if (shifts.Length is < 1 or > 32 || (axes.IsEmpty ? shifts.Length != 1 : shifts.Length != axes.Length) ||
            shifts.Contains(long.MinValue))
            throw new InvalidDataException("A circular shift requires one invertible displacement per axis.");
        Shifts = [.. shifts];
        Axes = [.. axes];
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

/// <summary>Positive quarter turns are counter-clockwise in the ordered plane.</summary>
public sealed record QuarterTurn : PortableOperation
{
    public int Turns { get; }
    public long First { get; }
    public long Second { get; }
    public bool SwapsAxes => (Turns & 1) != 0;

    public QuarterTurn(long turns, long first, long second) : base(OperationKind.Rot90)
    {
        Turns = (int)(turns & 3);
        First = first;
        Second = second;
    }

    public (int First, int Second) Axes(int rank)
    {
        long a = First < 0 ? First + rank : First;
        long b = Second < 0 ? Second + rank : Second;
        if ((ulong)a >= (uint)rank || (ulong)b >= (uint)rank || a == b)
            throw new InvalidDataException("A quarter turn requires two distinct axes.");
        return ((int)a, (int)b);
    }

    public long Workspace(int bytes) => Turns switch
    {
        0 => 0,
        2 => 8 * sizeof(long),
        _ => (long)bytes + 4 * sizeof(long)
    };

    public override bool Accepts(int inputs) => inputs == 1;
}
