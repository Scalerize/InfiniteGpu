namespace InfiniteGPU.Compute.Planning;

/// <summary>Cost of a single Strassen-Winograd level for [rows, inner] × [inner, columns].</summary>
public readonly record struct MatrixShape(long Rows, long Inner, long Columns)
{
    // Do not pad a short or awkward multiplication. The ordinary BLAS kernel keeps its original layout.
    public bool CanSplit => Rows > 1 && Inner > 1 && Columns > 1 && ((Rows | Inner | Columns) & 1) == 0;

    // Four transformed weight quadrants are retained for immutable parameters.
    public long TransformBytes => checked(Inner * Columns * sizeof(float));

    // The normal output is already included in the live tensor estimate. Four input quadrants,
    // the recombination products, a reference output and the comparison tensor can overlap in a trial.
    public long ScratchBytes => checked((Rows * Inner + 3L * Rows * Columns) * sizeof(float));

    public long TrialBytes => checked(ScratchBytes + TransformBytes);

    // dX = dY W uses the transpose of the frozen operator. Its scratch cost is asymmetric.
    public MatrixShape ForInputGradient() => new(Rows, Columns, Inner);

    public bool WorthMeasuring
    {
        get
        {
            if (!CanSplit) return false;
            // Seven products instead of eight save m*k*n/4 floating point operations.
            // Compare that to streaming the input, weight and output combinations through cache.
            double savings = 0.25 * Rows * Inner * Columns;
            double traffic = 3.0 * sizeof(float) * ((double)Rows * Inner + (double)Inner * Columns +
                1.75 * Rows * Columns);
            return savings > 2 * traffic;
        }
    }

    public long Reserve(long limit) =>
        limit > 0 && WorthMeasuring && TrialBytes <= limit ? TrialBytes : 0;

    private long ReserveBatch(long limit)
    {
        // Packed training rows vary up to the chunk limit. An odd maximum or a long final
        // sequence must not exclude smaller even products that fit on this worker.
        if (limit <= TransformBytes || Rows < 2) return 0;
        long affordable = (limit - TransformBytes) / checked((Inner + 3 * Columns) * sizeof(float));
        long rows = Math.Min(Rows, affordable) & ~1L;
        return (this with { Rows = rows }).Reserve(limit);
    }

    public static long DecoderBytes(TransformerShape model, int rows, long limit, bool training = false)
    {
        if (limit == 0 || model.Gated is { HasDenseProjection: false }) return 0;
        long width = model.Width, expansion = model.Expansion;
        Span<MatrixShape> candidates =
        [
            new(rows, width, model.QueryWidth), new(rows, width, model.KeyValueWidth),
            new(rows, width, model.QueryWidth + 2L * model.KeyValueWidth), new(rows, model.QueryWidth, width),
            new(rows, width, expansion), new(rows, width, 2 * expansion), new(rows, expansion, width)
        ];
        long budget = 0;
        foreach (var shape in candidates)
        {
            budget = Math.Max(budget, training ? shape.ReserveBatch(limit) : shape.Reserve(limit));
            if (training) budget = Math.Max(budget, shape.ForInputGradient().ReserveBatch(limit));
        }
        return budget;
    }
}
