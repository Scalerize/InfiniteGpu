using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Bounded strided selection. The axes are normalized once. Ends are exclusive.
/// A one-index selection removes its axis after slicing, without exporting a view.</summary>
public sealed record SliceOperation : PortableOperation
{
    public int Rank { get; }
    public ImmutableArray<long> Starts { get; }
    public ImmutableArray<long> Ends { get; }
    public ImmutableArray<long> Axes { get; }
    public ImmutableArray<long> Steps { get; }
    public bool RemoveAxis { get; }

    public SliceOperation(int rank, ReadOnlySpan<long> starts, ReadOnlySpan<long> ends,
        ReadOnlySpan<long> axes, ReadOnlySpan<long> steps, bool removeAxis = false) : base(OperationKind.Slice)
    {
        int count = starts.Length;
        if (rank is < 1 or > 32 || count < 1 || count > rank || ends.Length != count ||
            !axes.IsEmpty && axes.Length != count || !steps.IsEmpty && steps.Length != count ||
            removeAxis && count != 1) throw Invalid();
        Span<long> normalized = stackalloc long[count];
        Span<long> strides = stackalloc long[count];
        uint seen = 0;
        for (int i = 0; i < count; ++i)
        {
            long axis = axes.IsEmpty ? i : axes[i];
            if (axis < 0) axis += rank;
            long stride = steps.IsEmpty ? 1 : steps[i];
            if ((ulong)axis >= (uint)rank || (seen & (1u << (int)axis)) != 0 ||
                stride is 0 or < -int.MaxValue or > int.MaxValue) throw Invalid();
            seen |= 1u << (int)axis;
            normalized[i] = axis;
            strides[i] = stride;
        }
        Rank = rank;
        Starts = [.. starts];
        Ends = [.. ends];
        Axes = [.. normalized];
        Steps = [.. strides];
        RemoveAxis = removeAxis;
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public long[] OutputShape(ReadOnlySpan<long> dimensions)
    {
        if (dimensions.Length != Rank) throw Invalid();
        var result = dimensions.ToArray();
        for (int i = 0; i < Axes.Length; i++)
        {
            int axis = (int)Axes[i];
            long extent = dimensions[axis], step = Steps[i];
            if (extent is <= 0 or > int.MaxValue) throw Invalid();
            long first = Starts[i] >= 0 ? Starts[i] : Starts[i] + extent;
            long stop = Ends[i] >= 0 ? Ends[i] : Ends[i] + extent;
            long last = step > 0 ? extent : extent - 1;
            first = Math.Clamp(first, 0, last);
            stop = Math.Clamp(stop, step > 0 ? 0 : -1, last);
            long width = step > 0 ? stop - first : first - stop;
            // The common dense tensor representation excludes empty results.
            if (width <= 0) throw Invalid();
            result[axis] = 1 + (width - 1) / Math.Abs(step);
        }
        if (!RemoveAxis) return result;
        int selected = (int)Axes[0];
        if (result[selected] != 1) throw Invalid();
        return [.. result.AsSpan(0, selected), .. result.AsSpan(selected + 1)];
    }

    private static InvalidDataException Invalid() => new("Invalid portable slice parameters or extent.");
}
