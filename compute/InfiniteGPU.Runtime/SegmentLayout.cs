using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal sealed class SegmentLayout
{
    internal TensorSpec Output { get; }
    internal int Batches { get; }
    internal int Rows { get; }
    internal int Segments { get; }
    internal int Width { get; }
    internal long Work { get; }

    internal SegmentLayout(SegmentReduction op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length)) throw Invalid();
        var values = inputs[^2];
        var lengths = inputs[^1];
        var shape = values.Dimensions.AsSpan();
        int axis = op.Axis < 0 ? op.Axis + shape.Length : op.Axis;
        if (values.Type != ScalarType.Float32 || lengths.Type != ScalarType.Int64 ||
            (uint)axis >= shape.Length || lengths.Dimensions.Length != axis + 1 ||
            !shape[..axis].SequenceEqual(lengths.Dimensions.AsSpan()[..axis])) throw Invalid();
        Segments = (int)lengths.Dimensions[axis];
        Batches = lengths.Bytes / sizeof(long) / Segments;
        Rows = (int)shape[axis];
        Width = values.Bytes / sizeof(float) / Batches / Rows;
        var reduced = new TensorSpec(values.Type, [.. lengths.Dimensions, .. shape[(axis + 1)..]]);
        if (op.Gradient && (!reduced.Matches(inputs[0]) || !reduced.Matches(inputs[1]))) throw Invalid();
        Output = op.Gradient ? values : reduced;
        // A product derivative at zero or NaN needs the ordered product
        // excluding that specific element. Keep even the worst case bounded.
        bool exclusive = op.Gradient && op.Method == SegmentMethod.Product;
        if (exclusive && Rows > 128) throw new NotSupportedException("Product adjoints are bounded to 128 rows.");
        Work = checked((long)Batches * Width * ((exclusive ? Rows + 2L : 3L) * Rows + Segments));
    }

    private static InvalidDataException Invalid() => new("Incompatible segment shapes or types.");
}

internal readonly record struct EmbeddingRenormLayout
{
    internal TensorSpec Output { get; }
    internal int Rows { get; }
    internal int Width { get; }
    internal int Workspace => (Rows + 7) / 8;
    internal long Work { get; }

    internal EmbeddingRenormLayout(TensorSpec matrix, TensorSpec indices)
    {
        if (matrix.Type != ScalarType.Float32 || matrix.Dimensions.Length != 2 || indices.Type != ScalarType.Int64)
            throw new InvalidDataException("Embedding normalization requires a matrix and Int64 indices.");
        Output = matrix;
        Rows = (int)matrix.Dimensions[0];
        Width = (int)matrix.Dimensions[1];
        Work = matrix.Bytes / sizeof(float) + indices.Bytes / sizeof(long) +
            (long)Math.Min(Rows, indices.Bytes / sizeof(long)) * (3L * Width + 2);
    }
}
