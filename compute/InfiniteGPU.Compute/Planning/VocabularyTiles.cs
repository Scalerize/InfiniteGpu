namespace InfiniteGPU.Compute.Planning;

/// <summary>One memory contract for the two exact vocabulary loss kernels. A streamed CPU
/// projection slices the vocabulary. The autograd fallback slices token rows instead.</summary>
public static class VocabularyTiles
{
    private const int StandardElements = 8 * 1024 * 1024;
    private const int CompactElements = PipelinePlanner.ConversionBufferBytes / sizeof(float);

    public static int Columns(int vocabulary, int width, int tokens) =>
        Math.Min(vocabulary, Math.Max(1, CompactElements / Math.Max(width, tokens)));

    public static int TokenRows(TransformerShape model, Workload job) =>
        Math.Max(1, (Compact(job) ? CompactElements : StandardElements) / model.Vocabulary);

    private static bool Compact(Workload job) => job.StreamWeights || job.CheckpointActivations;

    internal static long TrainingBytes(TransformerShape model, Workload job)
    {
        checked
        {
            long tokens = job.ChunkTokens;
            long hidden = tokens * model.Width;
            bool transformed = model.Gated != null || model.Residuals?.FinalCap != null;
            if (!Compact(job))
            {
                long elements = Math.Max(model.Vocabulary, Math.Min(tokens * model.Vocabulary, StandardElements));
                return ((transformed ? 4L : 3L) * elements + hidden) * sizeof(float);
            }

            // Always reserve the autograd path. BF16, accelerators and transposed
            // packed matrices need complete vocabulary rows, even without SIMD.
            long logits = Math.Min(tokens, TokenRows(model, job)) * model.Vocabulary;
            long autograd = (transformed ? 8L : 5L) * logits + 2 * hidden + 8 * tokens;
            // Numerator, gathered targets, optional rounded input, scores, soft-cap
            // slopes and the per-row reduction vectors. Matrix conversion tiles are
            // already reserved once in the stage's streamed weight budget.
            long scores = tokens * Columns(model.Vocabulary, model.Width, job.ChunkTokens);
            long streamed = 3 * hidden + 2 * scores + 16 * tokens;
            return Math.Max(autograd, streamed) * sizeof(float);
        }
    }
}
