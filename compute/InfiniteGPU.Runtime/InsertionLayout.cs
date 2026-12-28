using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>One sorted row for all queries, or matching batches of sorted and query rows.</summary>
public sealed class InsertionLayout
{
    public int Rows { get; }
    public int Width { get; }
    public int Columns { get; }
    public int Rounds { get; }
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long Work { get; }

    public InsertionLayout(TensorSpec sorted, TensorSpec queries)
    {
        var shape = sorted.Dimensions.AsSpan();
        var values = queries.Dimensions.AsSpan();
        if (shape.Length == 0 || sorted.Type != queries.Type ||
            sorted.Type is not (ScalarType.Float32 or ScalarType.Int64) ||
            shape.Length > 1 && (values.Length != shape.Length || !shape[..^1].SequenceEqual(values[..^1])))
            throw new InvalidDataException("A search needs compatible sorted and query rows of the same type.");
        int element = sorted.Type == ScalarType.Int64 ? sizeof(long) : sizeof(float);
        Width = (int)shape[^1];
        Rows = sorted.Bytes / element / Width;
        long count = queries.Bytes / element;
        Columns = checked((int)count / Rows);
        Rounds = 1 + System.Numerics.BitOperations.Log2((uint)Width);
        Output = new(ScalarType.Int64, values);
        // Two flattened inputs, shapes and scalars, then two initial vectors of bounds.
        // Each round needs six Int64 results, five masks and the current boundary values.
        Workspace = (long)sorted.Bytes + queries.Bytes + (8 + values.Length) * sizeof(long)
            + count * (2 * sizeof(long) + Rounds * (6 * sizeof(long) + 5 * sizeof(bool) + element));
        Work = (long)Rows * Width + count * (4 + 12 * Rounds);
    }
}
