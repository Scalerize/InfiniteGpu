using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>One axis of a rectangular coordinate grid, in the requested dimension order.</summary>
public sealed record MeshCoordinate : PortableOperation
{
    public ImmutableArray<long> Shape { get; }
    public int Axis { get; }

    public MeshCoordinate(ReadOnlySpan<long> shape, int axis) : base(OperationKind.MeshGrid)
    {
        if (shape.Length is < 1 or > 8 || (uint)axis >= shape.Length)
            throw new InvalidDataException("Invalid mesh rank or axis.");
        long bytes = sizeof(float);
        foreach (long side in shape)
        {
            if (side < 1 || side > int.MaxValue / bytes)
                throw new InvalidDataException("Invalid mesh extent.");
            bytes *= side;
        }
        Shape = [.. shape];
        Axis = axis;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

/// <summary>Partition each input, zero-pad incomplete chunks, then concatenate flattened chunks in order.</summary>
public sealed record ChunkConcatenation : PortableOperation
{
    public long Axis { get; }
    public int Chunks { get; }

    public ChunkConcatenation(long axis, long chunks) : base(OperationKind.ChunkConcat)
    {
        if (chunks is < 1 or > int.MaxValue) throw new InvalidDataException("Invalid chunk count.");
        Axis = axis;
        Chunks = (int)chunks;
    }

    public override bool Accepts(int inputs) => inputs is >= 1 and <= 64;
}

/// <summary>One dense template projected from a consecutive interval of a flattened tensor.</summary>
public sealed record FlatSection : PortableOperation
{
    public long Offset { get; }
    public ImmutableArray<long> Shape { get; }
    public long End { get; }

    public FlatSection(long offset, ReadOnlySpan<long> shape) : base(OperationKind.Slice)
    {
        long elements = 1;
        if (offset is < 0 or > int.MaxValue || shape.Length > 8) throw Invalid();
        foreach (long d in shape)
        {
            if (d < 1 || d > int.MaxValue / sizeof(float) / elements) throw Invalid();
            elements *= d;
        }
        if (offset + elements > int.MaxValue / sizeof(float)) throw Invalid();
        Offset = offset;
        Shape = [.. shape];
        End = offset + elements;

        static InvalidDataException Invalid() => new("Invalid flattened feature interval.");
    }

    public override bool Accepts(int inputs) => inputs == 1;
}

/// <summary>Gather increasing tuples of positions in lexicographic order, preserving repeated input values.</summary>
public sealed record CombinationRows : PortableOperation
{
    public int Width { get; }
    public bool Replacement { get; }

    public CombinationRows(long width, bool replacement) : base(OperationKind.Gather)
    {
        if (width is < 1 or > 8) throw new NotSupportedException("Combination width must be between one and eight.");
        Width = (int)width;
        Replacement = replacement;
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public int Count(long length)
    {
        if (length < 1 || length > int.MaxValue || !Replacement && length < Width)
            throw new NotSupportedException("A combination must produce a positive number of rows.");
        long n = Replacement ? length + Width - 1 : length;
        long rows = 1;
        // Every intermediate binomial coefficient is non-decreasing. Bound
        // the complete index table before allocation, including repetitions.
        for (int i = 1; i <= Width; ++i)
        {
            rows = rows * (n - Width + i) / i;
            if (rows > 65536 / Width)
                throw new NotSupportedException("Combination index data exceeds the 512 KiB limit.");
        }
        return (int)rows;
    }
}

public sealed record SequenceAssembly : PortableOperation
{
    public SequenceAssembly(OperationKind kind) : base(kind)
    {
        if (kind is not (OperationKind.FlattenDense or OperationKind.CartesianProduct or OperationKind.BlockDiagonal))
            throw new ArgumentOutOfRangeException(nameof(kind));
    }

    // Single-item flatten and Cartesian product can alias their operand, unlike a fresh assembly.
    public override bool Accepts(int inputs) => Kind switch
    {
        OperationKind.CartesianProduct => inputs is >= 2 and <= 8,
        OperationKind.FlattenDense => inputs is >= 2 and <= 64,
        _ => inputs is >= 1 and <= 64
    };
}
