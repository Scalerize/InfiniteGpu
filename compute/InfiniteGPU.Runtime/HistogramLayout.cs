using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly struct HistogramLayout
{
    internal TensorSpec Output { get; }
    internal int Samples { get; }
    internal long Work { get; }

    internal HistogramLayout(Histogram operation, TensorSpec[] inputs)
    {
        if (!operation.Accepts(inputs.Length)) throw Invalid();
        var sample = inputs[0];
        var dimensions = sample.Dimensions.AsSpan();
        bool counts = operation.Method == HistogramMethod.Counts;
        if (sample.Type != (counts ? ScalarType.Int64 : ScalarType.Float32) ||
            counts && dimensions.Length != 1) throw Invalid();
        if (operation.CoordinateRows)
        {
            if (dimensions.Length < 2 || dimensions[^1] != operation.Dimensions) throw Invalid();
            dimensions = dimensions[..^1];
        }
        Samples = sample.Bytes / (counts ? sizeof(long) : sizeof(float)) / operation.Dimensions;
        if (Samples == 0 || !counts && Samples > (1 << 24) ||
            operation.Weighted && (inputs[^1].Type != ScalarType.Float32 ||
                !dimensions.SequenceEqual(inputs[^1].Dimensions.AsSpan()))) throw Invalid();
        long edges = 0;
        for (int axis = 0; axis < operation.Dimensions; ++axis)
        {
            long length = operation.Bins[axis] + 1;
            if (operation.Method == HistogramMethod.Explicit &&
                (inputs[axis + 1].Type != ScalarType.Float32 ||
                    inputs[axis + 1].Dimensions is not [var declared] || declared != length))
                throw Invalid();
            edges += length;
        }
        Output = operation.EdgeAxis >= 0
            ? new(ScalarType.Float32, [operation.Bins[operation.EdgeAxis] + 1])
            : new(counts && !operation.Weighted ? ScalarType.Int64 : ScalarType.Float32, operation.Bins.AsSpan());
        // Bin count <= 2^16. Charge the worst binary search, extrema, normalization
        // and the full output write even for samples outside the selected range.
        Work = counts ? 4L * Samples + operation.Bins[0] :
            28L * Samples * operation.Dimensions + 5L * edges +
            (1L + (operation.Density ? 8L * operation.Dimensions : 0)) * (Output.Bytes / sizeof(float));
    }

    private static InvalidDataException Invalid() => new("Histogram inputs do not match the fixed bin profile.");
}
