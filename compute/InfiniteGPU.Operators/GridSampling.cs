using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

public enum GridInterpolation { Linear, Nearest, Cubic }
public enum GridPadding { Zeros, Border, Reflection }

/// <summary>Normalized coordinates ordered x, y, then optionally z. Channels precede spatial axes.</summary>
public sealed record GridSampling : PortableOperation
{
    public int Rank { get; }
    public GridInterpolation Interpolation { get; }
    public GridPadding Padding { get; }
    public bool AlignCorners { get; }
    public bool ReflectBeforeRounding { get; }

    public GridSampling(int rank, GridInterpolation interpolation, GridPadding padding, bool alignCorners,
        bool reflectBeforeRounding = false)
        : base(OperationKind.GridSample)
    {
        if (rank is not (4 or 5) || !Enum.IsDefined(interpolation) || !Enum.IsDefined(padding) ||
            rank == 5 && interpolation == GridInterpolation.Cubic)
            throw new NotSupportedException("Unsupported grid interpolation or spatial rank.");
        Rank = rank;
        Interpolation = interpolation;
        Padding = padding;
        ReflectBeforeRounding = reflectBeforeRounding && !alignCorners &&
            padding == GridPadding.Reflection && interpolation == GridInterpolation.Nearest;
        AlignCorners = alignCorners;
    }

    public override bool Accepts(int inputs) => inputs == 2;

    public long[] Resolve(ReadOnlySpan<long> data, ReadOnlySpan<long> grid)
    {
        if (data.Length != Rank) throw new InvalidDataException("Mismatched sampling rank.");
        // A singleton aligned axis has no reflection period.
        if (Padding == GridPadding.Reflection && AlignCorners && data[2..].Contains(1L))
            throw new NotSupportedException("An aligned reflection needs at least two points per axis.");
        return Dimensions(data, grid);
    }

    public static long[] Dimensions(ReadOnlySpan<long> data, ReadOnlySpan<long> grid)
    {
        if (data.Length < 3 || grid.Length != data.Length || grid[0] != data[0] || grid[^1] != data.Length - 2)
            throw new InvalidDataException("Incompatible sampling coordinates.");
        return [data[0], data[1], .. grid[1..^1]];
    }

    // The portable graph bounds coordinates before calling a native sampling kernel.
    public long Workspace(int bytes) => checked((Padding == GridPadding.Reflection ? 8L : 3L) * bytes + 32);

    public int Taps => Interpolation switch
    {
        GridInterpolation.Nearest => 1,
        GridInterpolation.Linear => 1 << (Rank - 2),
        _ => 16
    };
}

/// <summary>One normalized 2D or 3D affine transform per batch item. Size includes the channel axis.</summary>
public sealed record AffineGrid : PortableOperation
{
    public ImmutableArray<long> Size { get; }
    public bool AlignCorners { get; }

    public AffineGrid(ReadOnlySpan<long> size, bool alignCorners) : base(OperationKind.AffineGrid)
    {
        if (size.Length is not (4 or 5) || size.ContainsAnyExceptInRange(1L, int.MaxValue))
            throw new InvalidDataException("An affine grid needs a positive NCHW or NCDHW size.");
        Size = [.. size];
        AlignCorners = alignCorners;
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public static long[] Dimensions(ReadOnlySpan<long> transform, ReadOnlySpan<long> size)
    {
        int axes = size.Length - 2;
        if (axes is not (2 or 3) || transform is not [long batch, long rows, long columns] ||
            batch != size[0] || rows != axes || columns != axes + 1)
            throw new InvalidDataException("Mismatched affine transform and target size.");
        return [batch, .. size[2..], axes];
    }

    public long Workspace(int bytes)
    {
        // Base mesh, transposed mesh and a transformed batch coexist in the CPU kernel.
        long coordinates = bytes / Size[0];
        long vectors = 0;
        foreach (long axis in Size.AsSpan()[2..]) vectors += axis;
        return checked(3 * coordinates + sizeof(float) * vectors + sizeof(long) * Size.Length +
            (AlignCorners && Size.AsSpan()[2..].Contains(1L) ? sizeof(float) * (12 * Size[0] + 4) : 0));
    }
}
