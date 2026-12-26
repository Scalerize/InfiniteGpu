namespace InfiniteGPU.Compute.Planning;

/// <summary>Cold preparation and one subsequent forward pass. Only the latter repeats during generation.</summary>
public readonly record struct WeightReads(long PreparationBytes, long PassBytes);

public static partial class PipelinePlanner
{
    public static WeightReads ColdReads(TransformerShape model, Workload job, LayerRange range, long disk)
    {
        long weights = range.Slice is { } slice
            ? TensorStorage.Measure(model, job.SourceWeightBytes ?? job.WeightBytes).NetworkBytes(slice)
            : StoredBytes(model, job, range);
        var reload = job.PhaseWeights ? Reload(model, job, range, disk) : default;
        long other = range.Start == 0 && range.Slice is not { Index: > 0 }
            ? checked(job.LeaderTokenizerFileBytes + job.LeaderMediaFileBytes) : 0;
        if (reload.Bytes > weights || reload.OmittedBytes > weights - reload.Bytes)
            throw new InvalidDataException("A weight phase exceeds the stage storage budget.");
        return new(checked(weights - reload.Bytes - reload.OmittedBytes + other), reload.Bytes);
    }

    // All workers fetch in parallel before the first frame. Subsequent frames are limited by
    // both the slowest stage and the number of independent sequences circulating in the pipeline.
    private readonly record struct PathCost(double Load, double Chain, double Bottleneck)
    {
        public PathCost Append(double cold, double compute) =>
            new(Math.Max(Load, cold), Chain + compute, Math.Max(Bottleneck, compute));

        public PathCost Extend(PathCost suffix) =>
            new(Math.Max(Load, suffix.Load), Chain + suffix.Chain, Math.Max(Bottleneck, suffix.Bottleneck));

        public double Total(long frames, int parallel) =>
            Load + Chain + (frames - 1) * Math.Max(Bottleneck, Chain / parallel);

        public bool Dominates(PathCost other, bool trackBottleneck) =>
            Load <= other.Load && Chain <= other.Chain && (!trackBottleneck || Bottleneck <= other.Bottleneck);
    }

    private static double FetchSeconds(TransformerShape model, Workload job, WorkerOffer worker, LayerRange range,
        double bandwidthWeight, VariableWork? work = null) =>
        FetchBytes(model, job, worker, range, work) * bandwidthWeight / worker.LinkBytesPerSecond;

    // A public decoder context can shorten a position interval. Whether the matrix
    // actually needs disk intervals depends on the cut and each worker's allowance.
    private static bool PositionIntervals(TransformerShape model, Workload job) =>
        job.SliceWeightRows && model.LearnedPositions && job.ContextTokens < model.Context;

    private static bool VariableFetch(TransformerShape model, Workload job) =>
        Variable(model) || PositionIntervals(model, job);

    private static long FetchBytes(TransformerShape model, Workload job, WorkerOffer worker, LayerRange range,
        VariableWork? work = null)
    {
        long media = range.Start == 0 ? job.LeaderMediaFileBytes : 0;
        if (worker.Cached) return media;
        long bytes = work?.Stored(range) ?? StoredBytes(model, job, range);
        if (worker.CachedRange is { } cached)
        {
            int from = Math.Max(range.Start, cached.Start);
            int to = Math.Min(range.End, cached.End);
            if (from < to) bytes -= work?.Stored(new(from, to - from)) ?? StoredBytes(model, job, new(from, to - from));
        }
        if (range.Start == 0 && worker.CachedRange?.Start != 0)
        {
            if (PositionIntervals(model, job))
                bytes -= Reload(model, job, range, worker.CacheLimitBytes).OmittedBytes;
            bytes = checked(bytes + job.LeaderTokenizerFileBytes);
        }
        return checked(Math.Max(0, bytes) + media);
    }

    private static UInt128 TransferBytes(TransformerShape model, Workload job, WorkerOffer worker, LayerRange range,
        long frames)
    {
        UInt128 bytes = (ulong)FetchBytes(model, job, worker, range);
        if (!job.PhaseWeights) return bytes;
        var repeats = (UInt128)frames * (job.Training ? 2u : 1u) - 1;
        return bytes + repeats * (ulong)Reload(model, job, range, worker.CacheLimitBytes).Bytes;
    }

    private static int Parallelism(Workload job, PlacementOptions options) =>
        job.Training ? job.ConcurrentSequences : Math.Min(job.ConcurrentSequences, options.InferenceSequences);
}
