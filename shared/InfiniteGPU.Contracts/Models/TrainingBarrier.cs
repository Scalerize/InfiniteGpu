namespace InfiniteGPU.Contracts.Models;

/// <summary>Rules shared by the coordinator and the isolated training process.</summary>
public static class TrainingBarrier
{
    public const int MaximumWorkers = 256;

    /// <summary>A partitioned forward/backward program has a single commit point after all its gradients arrive.</summary>
    public static void ValidateStep(TrainingRoundDto round, TrainingCheckpointReportDto report)
    {
        TrainingShardPlanner.ValidateRound(round);
        ValidateReport(round, report);
        if (round.BaseCheckpoint == null || !round.IsSynchronous || round.Workers.Count != 0 ||
            report.TrainableSha256 != null && !TrainingShardPlanner.IsDigest(report.TrainableSha256) ||
            report.ShardIndex != -1 || report.OptimizerSteps != 1 || report.BatchCount != 1 ||
            report.SampleCount != TrainingShardPlanner.ComputeWindow(round, report.TotalSampleCount).Count ||
            report.Encoding != (round.WritesCompact ? TrainingCheckpointEncoding.GlobalParameters :
                TrainingCheckpointEncoding.Complete) ||
            round.WritesCompact && (report.CheckpointBytes <= TrainingCheckpointEncoding.HeaderBytes ||
                (report.CheckpointBytes - TrainingCheckpointEncoding.HeaderBytes) % sizeof(float) != 0))
            throw new InvalidOperationException("The update does not match the distributed gradient program.");
    }

    public static void ValidateWorker(TrainingRoundDto round, int index, int count,
        int batchSize, int accumulation, TrainingCheckpointReportDto report)
    {
        TrainingShardPlanner.ValidateRound(round);
        ValidateReport(round, report);
        if (count is < 1 or > MaximumWorkers || report.TotalSampleCount < count ||
            index < 0 || index >= count || report.ShardIndex != index)
            throw new InvalidOperationException("Checkpoint belongs to another training shard.");
        if (round.IsSynchronous && (round.GlobalBatchSize != batchSize || accumulation != 1))
            throw new InvalidOperationException("A synchronous update requires one optimizer step per global batch.");
        if (count == 1 && !round.IsSynchronous ? report.Encoding != TrainingCheckpointEncoding.Complete :
            report.Encoding != TrainingCheckpointEncoding.TrainableParameters ||
            report.CheckpointBytes <= TrainingCheckpointEncoding.HeaderBytes ||
            (report.CheckpointBytes - TrainingCheckpointEncoding.HeaderBytes) % sizeof(float) != 0)
            throw new InvalidOperationException("Unexpected checkpoint encoding.");

        var (_, samples) = TrainingShardPlanner.ComputeRange(round, report.TotalSampleCount, index, count);
        var (batches, steps) = TrainingShardPlanner.ComputeSteps(samples, round.EpochCount, batchSize, accumulation);
        if (report.SampleCount != samples || report.BatchCount != batches || report.OptimizerSteps != steps)
            throw new InvalidOperationException("Checkpoint does not cover its training shard.");
    }

    /// <summary>Validate all workers in shard order before reading their checkpoint files.</summary>
    public static (int Samples, long Batches, long Steps, double MeanLoss) ValidateCohort(
        TrainingRoundDto round, int count, int batchSize, int accumulation, IReadOnlyList<TrainingCheckpointReportDto> reports)
    {
        if (count is < 1 or > MaximumWorkers || count == 1 && !round.IsSynchronous || reports.Count != count)
            throw new InvalidOperationException("Incomplete training barrier.");

        long batches = 0, steps = 0;
        double mean = 0;
        var samples = 0;
        for (var i = 0; i < count; ++i)
        {
            var report = reports[i] ?? throw new InvalidOperationException("Missing training report.");
            ValidateWorker(round, i, count, batchSize, accumulation, report);
            if (report.TotalSampleCount != reports[0].TotalSampleCount || report.CheckpointBytes != reports[0].CheckpointBytes ||
                report.ReusableBaseBytes != reports[0].ReusableBaseBytes ||
                !report.GraphSha256.Equals(reports[0].GraphSha256, StringComparison.OrdinalIgnoreCase) ||
                !report.SourceSha256.Equals(reports[0].SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                !report.WorkloadSha256.Equals(reports[0].WorkloadSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Workers did not train from the same model, dataset and checkpoint.");

            checked
            {
                batches += report.BatchCount;
                steps += report.OptimizerSteps;
                samples += report.SampleCount;
            }
            mean += (report.MeanLoss - mean) * ((double)report.SampleCount / samples);
        }
        var expected = TrainingShardPlanner.ComputeWindow(round, reports[0].TotalSampleCount);
        if (samples != expected.Count || !double.IsFinite(mean))
            throw new InvalidOperationException("The worker reports do not cover the expected dataset.");

        return (samples, batches, steps, mean);
    }

    public static TrainingCheckpointReportDto Summarize(TrainingRoundDto round, int count,
        int batchSize, int accumulation, IReadOnlyList<TrainingCheckpointReportDto> reports,
        string checkpointSha256, long checkpointBytes)
    {
        var (samples, batches, steps, mean) = ValidateCohort(round, count, batchSize, accumulation, reports);
        return reports[0] with
        {
            ShardIndex = -1,
            Encoding = round.WritesCompact ? TrainingCheckpointEncoding.GlobalParameters : TrainingCheckpointEncoding.Complete,
            SampleCount = samples,
            BatchCount = round.IsSynchronous ? 1 : batches,
            OptimizerSteps = round.IsSynchronous ? 1 : steps,
            MeanLoss = mean,
            CheckpointSha256 = checkpointSha256,
            CheckpointBytes = checkpointBytes
        };
    }

    public static void ValidateAggregate(TrainingRoundDto round, int count,
        int batchSize, int accumulation, TrainingCheckpointReportDto aggregate)
    {
        ValidateReport(round, aggregate);
        if (round.WritesCompact && (round.Workers.Count == 0 || aggregate.CheckpointBytes != round.Workers[0].CheckpointBytes))
            throw new InvalidOperationException("The merged vector has an unexpected size.");
        var expected = Summarize(round, count, batchSize, accumulation, round.Workers,
            aggregate.CheckpointSha256, aggregate.CheckpointBytes);
        // Allow a last-bit difference in weighted loss on different CPU architectures.
        if (Math.Abs(expected.MeanLoss - aggregate.MeanLoss) > 1e-12 * Math.Max(1, Math.Abs(expected.MeanLoss)) ||
            aggregate with { MeanLoss = expected.MeanLoss } != expected)
            throw new InvalidOperationException("The aggregate does not correspond to this round.");
    }

    private static void ValidateReport(TrainingRoundDto round, TrainingCheckpointReportDto report)
    {
        if (report.RoundIndex != round.Index || !double.IsFinite(report.MeanLoss) ||
            report.CheckpointBytes < 1 || report.CheckpointBytes > Array.MaxLength ||
            report.ReusableBaseBytes < 0 || report.ReusableBaseBytes > Array.MaxLength ||
            round.BaseCheckpoint is { } basis && (report.ReusableBaseBytes != basis.Bytes ||
                round.Index == 0 && !basis.Sha256.Equals(report.SourceSha256, StringComparison.OrdinalIgnoreCase)) ||
            !TrainingShardPlanner.IsDigest(report.CheckpointSha256) ||
            !TrainingShardPlanner.IsDigest(report.GraphSha256) ||
            !TrainingShardPlanner.IsDigest(report.WorkloadSha256) ||
            !TrainingShardPlanner.IsDigest(report.SourceSha256) ||
            (round.ExpectedSamples is { } samples && report.TotalSampleCount != samples) ||
            (round.ExpectedSourceSha256 is { } seed && !report.SourceSha256.Equals(seed, StringComparison.OrdinalIgnoreCase)) ||
            (round.ExpectedWorkloadSha256 is { } workload && !report.WorkloadSha256.Equals(workload, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Invalid checkpoint metadata or stale training round.");
    }
}
