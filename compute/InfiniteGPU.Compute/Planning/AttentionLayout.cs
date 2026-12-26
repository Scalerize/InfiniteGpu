namespace InfiniteGPU.Compute.Planning;

/// <summary>Exact counts of the stateful operators in a contiguous stage. A sliding layer needs
/// one window for decoding and a transient history for the current multi-token query.</summary>
public readonly record struct AttentionLayout(int Global, int Local, int Recurrent, int Convolutions)
{
    internal int Count => Global + Local;

    public static AttentionLayout For(TransformerShape model, LayerRange layers)
    {
        if (model.StateSpace != null) return new(0, 0, layers.Count, 0);
        if (layers.Slice is { Heads: 0 }) return default;
        if (model.Latent?.Loop is { } loop)
            return new(layers.Count, checked(loop.Overlap(layers) * (loop.Cycles - 1)), 0, 0);
        if (model.Hybrid is { } hybrid)
        {
            var operators = hybrid.Geometry.Operators.AsSpan(layers.Start, layers.Count);
            int full = operators.Count('f'), sliding = operators.Count('s');
            return new(full, sliding, 0, layers.Count - full - sliding);
        }

        int recurrent = model.Delta?.Pattern.AsSpan(layers.Start, layers.Count).Count('r') ?? 0;
        int attention = layers.Count - recurrent;
        if (model.SlidingWindow == 0 || attention == 0) return new(attention, 0, recurrent, 0);
        int local;
        if (recurrent > 0)
        {
            local = 0;
            for (int layer = layers.Start; layer < layers.End; ++layer)
                if (!model.Delta!.Recurrent(layer) && model.WindowFor(layer) > 0) local++;
        }
        else local = model.WindowPattern?.AsSpan(layers.Start, layers.Count).Count('s')
            ?? Math.Clamp(layers.End - model.FirstWindowLayer, 0, layers.Count);
        return new(attention - local, local, recurrent, 0);
    }

    public long HistoryBytes(TransformerShape model, Workload job)
    {
        long rows = (long)Global * job.ContextTokens + (long)Local * LocalCapacity(model, job);
        return checked(rows * 2 * model.KeyValueWidth * job.WeightBytes);
    }

    // Cross-attention retains one key and one value per source row per layer, independently
    // of the generated sequence length. Separate files reuse the same page scratch buffers.
    private long TotalHistory(TransformerShape model, Workload job) =>
        checked(HistoryBytes(model, job) + (long)Count * (model.CrossAttention?.SourceRows ?? 0)
            * 2 * model.KeyValueWidth * job.WeightBytes);

    internal long FileBytes(TransformerShape model, Workload job) =>
        checked(TotalHistory(model, job) * job.EvaluationSlots);

    internal long StateBytes(TransformerShape model, Workload job)
    {
        checked
        {
            long state = job.AttentionPageTokens > 0 ? 0 : TotalHistory(model, job);
            if (Recurrent > 0)
                state += Recurrent * (model.StateSpace?.RecurrentBytes(model.Expansion, job.WeightBytes)
                    ?? model.Delta!.RecurrentBytes(job.WeightBytes));
            if (Convolutions > 0)
                state += (long)Convolutions * Math.Min(model.Hybrid!.Geometry.Kernel - 1, job.ContextTokens)
                    * model.ConvolutionWidth * job.WeightBytes;
            return state * job.EvaluationSlots;
        }
    }

    public static int LocalCapacity(TransformerShape model, Workload job) =>
        model.Latent?.Loop is { } loop ? Math.Min(job.ContextTokens, loop.Window) :
            model.SlidingWindow == 1 ? 0 : Math.Min(job.ContextTokens, model.SlidingWindow);

    internal long Scores(TransformerShape model, Workload job)
    {
        if (Count == 0) return 0;
        checked
        {
            long tokens = job.ChunkTokens;
            if (job.AttentionPageTokens > 0)
            {
                // One request at a time owns the scratch buffers. Two K/V pages cover the
                // original file encoding and FP32 conversion. Scores are shared across pages.
                long page = job.AttentionPageTokens;
                long buffers = 4L * model.KeyValueWidth * page;
                long scores = (model.Heads + 2L) * tokens * page;
                long reduction = tokens * (4L * model.QueryWidth + 8L * model.Heads);
                return (buffers + scores + reduction) * sizeof(float) + RelativeScratch(page);
            }
            int window = model.Latent?.Loop?.Window ?? model.SlidingWindow;
            long localColumns = Local == 0 ? 0 : Math.Min(job.ContextTokens, tokens + window - 1L);
            long columns = Global == 0 ? localColumns : job.ContextTokens;
            long limit = PipelinePlanner.MaximumPrefixMaskBytes / job.WeightBytes;
            long cells = Math.Min(tokens * columns, Math.Max(tokens * tokens, Math.Max(columns, limit)));
            // Full and sliding layers can share their respective masks across RoPE frequencies.
            long masks = tokens == 1 ? 0 : Math.Min(tokens * localColumns, limit) +
                (Global == 0 ? 0 : Math.Min(tokens * job.ContextTokens, limit));
            long joined = tokens > 1 && window > 1 && job.ContextTokens > window
                ? 2 * localColumns * model.KeyValueWidth * job.WeightBytes : 0;
            if (model.Latent?.Loop != null && Local > 0)
                joined += 4L * model.Heads * (columns + localColumns) * sizeof(float);
            // Nonlinear logits need the score matrix and FP32 softmax result simultaneously.
            // One extra head covers the implicit causal mask during a first prefill.
            long planes = model.Residuals?.AttentionCap == null ? model.Heads
                : (job.WeightBytes == 2 ? 3L : 2L) * model.Heads + 1;
            long self = cells * planes * sizeof(float) + masks * job.WeightBytes + joined;
            long cross = model.CrossAttention is { } source
                ? Math.Min(tokens, source.PrefixTokens) * source.SourceRows * model.Heads * sizeof(float) : 0;
            return Math.Max(self, cross) + RelativeScratch(columns);

            // The common bias survives the cross-attention step. The managed and native
            // index vectors coexist, and the fixed prefix can contain multiple rows.
            long RelativeScratch(long keys) => model.CrossAttention is not { Relative: not null } relative ? 0 :
                checked(keys * Math.Min(tokens, relative.PrefixTokens) * (2L * sizeof(long) + model.Heads * sizeof(float)));
        }
    }
}
