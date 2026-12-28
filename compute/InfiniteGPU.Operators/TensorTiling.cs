using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Repeat whole blocks or individual elements. Block repetitions are
/// right-aligned, with any missing leading dimensions already resolved by the importer.</summary>
public sealed record TensorTiling : PortableOperation
{
    public ImmutableArray<long> Copies { get; }
    public long? Axis { get; }

    public TensorTiling(ReadOnlySpan<long> copies) : base(OperationKind.Tile)
    {
        if (copies.Length is < 1 or > 32) throw Invalid();
        foreach (long count in copies)
            if (count is < 1 or > int.MaxValue) throw Invalid();
        Copies = [.. copies];
    }

    /// <summary>A missing axis means that the input is flattened first.</summary>
    public TensorTiling(long count, long? axis) : base(OperationKind.RepeatInterleave)
    {
        if (count is < 1 or > int.MaxValue || axis is < -32 or >= 32) throw Invalid();
        Copies = [count];
        Axis = axis;
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public long[] OutputShape(ReadOnlySpan<long> shape)
    {
        if (shape.Length > 32) throw Invalid();
        if (Kind == OperationKind.Tile)
        {
            if (Copies.Length < shape.Length) throw Invalid();
            var dimensions = Copies.ToArray();
            int skip = dimensions.Length - shape.Length;
            for (int i = 0; i < shape.Length; i++)
                dimensions[skip + i] = Product(dimensions[skip + i], shape[i]);
            return dimensions;
        }
        if (Axis == null)
        {
            long length = Copies[0];
            foreach (long n in shape) length = Product(length, n);
            return [length];
        }
        var expanded = shape.ToArray();
        int axis = Dimension(shape.Length);
        expanded[axis] = Product(expanded[axis], Copies[0]);
        return expanded;
    }

    public int Dimension(int rank)
    {
        if (Axis is not long axis || rank is < 1 or > 32 || axis < -rank || axis >= rank) throw Invalid();
        return (int)(axis < 0 ? axis + rank : axis);
    }

    public long Workspace(int rank, int sourceBytes, int resultBytes)
    {
        if (Kind == OperationKind.RepeatInterleave)
            return (6L + (Axis == null ? 1 : rank)) * sizeof(long) + sourceBytes + resultBytes;
        return Copies.Length * sizeof(long) + (Copies.Length == rank ? 0L : Copies.Length * sizeof(long) + (long)sourceBytes);
    }

    private static long Product(long left, long right) =>
        right < 1 || right > int.MaxValue / left ? throw Invalid() : left * right;

    private static InvalidDataException Invalid() => new("Invalid repetition count, axis or resulting dimension.");
}
