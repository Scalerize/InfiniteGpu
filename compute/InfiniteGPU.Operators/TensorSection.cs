namespace InfiniteGPU.Compute.Operators;

/// <summary>A single projection of an axis partition. Sizes are computed without allocating the sibling results.</summary>
public readonly record struct TensorSection
{
    public long Start { get; }
    public long Length { get; }
    public int Count { get; }

    private TensorSection(long start, long length, int count) =>
        (Start, Length, Count) = (start, length, count);

    /// <summary>Fixed width except for the last section. The actual count can be smaller than requested.</summary>
    public static TensorSection FixedWidth(long extent, long width, int index)
    {
        if (extent <= 0 || width <= 0) throw Invalid();
        long parts = 1 + (extent - 1) / width;
        if (parts > int.MaxValue || (uint)index >= parts) throw Invalid();
        long start = width * index;
        return new(start, Math.Min(width, extent - start), (int)parts);
    }

    /// <summary>Use the ceiling width, with a possibly shorter final section.</summary>
    public static TensorSection Chunks(long extent, long requested, int index)
    {
        if (extent <= 0 || requested <= 0) throw Invalid();
        return FixedWidth(extent, 1 + (extent - 1) / requested, index);
    }

    /// <summary>Balanced partitions distribute the remainder over the first outputs.
    /// Equal partitions reject a remainder.</summary>
    public static TensorSection Sections(long extent, long parts, int index, bool equal)
    {
        if (extent < 0 || parts is <= 0 or > int.MaxValue || (uint)index >= parts) throw Invalid();
        long width = Math.DivRem(extent, parts, out long extra);
        if (equal && extra != 0) throw Invalid();
        return new(width * index + Math.Min(index, extra), width + (index < extra ? 1 : 0), (int)parts);
    }

    /// <summary>Validate the entire list, even if the caller only consumes a single port.</summary>
    public static TensorSection Sizes(long extent, ReadOnlySpan<long> sizes, int index)
    {
        if (extent < 0 || (uint)index >= sizes.Length) throw Invalid();
        long offset = 0, start = 0;
        for (int i = 0; i < sizes.Length; ++i)
        {
            if (i == index) start = offset;
            if ((ulong)sizes[i] > (ulong)(extent - offset)) throw Invalid();
            offset += sizes[i];
        }
        if (offset != extent) throw Invalid();
        return new(start, sizes[index], sizes.Length);
    }

    /// <summary>Slice boundaries wrap once, then clamp. Repeated or reversed cuts give empty sections.</summary>
    public static TensorSection Cuts(long extent, ReadOnlySpan<long> cuts, int index)
    {
        if (extent < 0 || (uint)index > cuts.Length || cuts.Length == int.MaxValue) throw Invalid();
        long start = index == 0 ? 0 : Boundary(cuts[index - 1]);
        long end = index == cuts.Length ? extent : Boundary(cuts[index]);
        return new(start, Math.Max(0, end - start), cuts.Length + 1);

        long Boundary(long value) => value < 0 ? Math.Max(0, value + extent) : Math.Min(value, extent);
    }

    public SliceOperation Select(int rank, long axis, bool removeAxis = false)
    {
        if (Length <= 0 || removeAxis && Length != 1) throw Invalid();
        return new(rank, [Start], [Start + Length], [axis], [], removeAxis);
    }

    private static InvalidDataException Invalid() => new("Invalid tensor partition or output position.");
}
