namespace InfiniteGPU.Contracts.Models;

public static class TrainingShardPlanner
{
    public const string LocalSgd = "local-sgd";
    public const string SynchronousSgd = "synchronous-sgd";

    public static (int Offset, int Count) ComputeRange(int sampleCount, int shardIndex, int shardCount)
    {
        if (sampleCount < 1) throw new ArgumentOutOfRangeException(nameof(sampleCount));
        if (shardCount < 1 || shardCount > sampleCount) throw new ArgumentOutOfRangeException(nameof(shardCount));
        if (shardIndex < 0 || shardIndex >= shardCount) throw new ArgumentOutOfRangeException(nameof(shardIndex));
        // A tensor leading dimension and the shard number are both 32-bit.
        // Their product need not fit in 32 bits, even for an admissible input.
        var start = (int)((long)sampleCount * shardIndex / shardCount);
        var end = (int)((long)sampleCount * (shardIndex + 1) / shardCount);
        return (start, end - start);
    }

    public static TrainingRoundDto FirstRound(int epochs, int localEpochs)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(epochs, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(localEpochs, 1);
        return new TrainingRoundDto
        {
            TotalEpochs = epochs,
            LocalEpochs = localEpochs,
            EpochCount = Math.Min(epochs, localEpochs)
        };
    }

    public static TrainingRoundDto FirstRound(int epochs, int localEpochs, string? aggregationStrategy, int batchSize,
        Guid? taskId = null)
    {
        var first = FirstRound(epochs, localEpochs) with { TaskId = taskId };
        ArgumentOutOfRangeException.ThrowIfNegative(batchSize);
        if (string.Equals(aggregationStrategy, LocalSgd, StringComparison.OrdinalIgnoreCase)) return first;
        if (!string.Equals(aggregationStrategy, SynchronousSgd, StringComparison.OrdinalIgnoreCase) || localEpochs != 1)
            throw new InvalidOperationException("Synchronous SGD requires exactly one global update per barrier.");
        return first with { GlobalBatchSize = batchSize };
    }

    /// <summary>The selected global window is split across active workers, including the final partial batch.</summary>
    public static (int Offset, int Count) ComputeWindow(TrainingRoundDto round, int sampleCount)
    {
        if (sampleCount < 1 || round.BatchOffset < 0 || round.BatchOffset >= sampleCount ||
            round.ExpectedSamples is { } expected && expected != sampleCount)
            throw new InvalidOperationException("The selected batch is outside the training dataset.");
        if (round.GlobalBatchSize is not > 0) return (0, sampleCount);
        var batches = 1L + (sampleCount - 1L) / round.GlobalBatchSize.Value;
        if (batches * round.TotalEpochs > int.MaxValue)
            throw new InvalidOperationException("The number of global updates exceeds the round counter.");
        return (round.BatchOffset, Math.Min(sampleCount - round.BatchOffset, round.GlobalBatchSize.Value));
    }

    public static (int Offset, int Count) ComputeRange(TrainingRoundDto round, int sampleCount,
        int shardIndex, int shardCount)
    {
        var window = ComputeWindow(round, sampleCount);
        var local = ComputeRange(window.Count, shardIndex, shardCount);
        return (checked(window.Offset + local.Offset), local.Count);
    }

    public static int ActiveWorkers(TrainingRoundDto round, int configured)
    {
        if (configured is < 2 or > TrainingBarrier.MaximumWorkers ||
            round.GlobalBatchSize is > 0 && round.GlobalBatchSize.Value < configured)
            throw new InvalidOperationException("A global batch needs at least one sample per requested worker.");
        if (round.IsSynchronous && round.BatchOffset > 0 && round.ExpectedSamples is { } size)
            return Math.Min(configured, ComputeWindow(round, size).Count);
        return configured;
    }

    public static TrainingRoundDto NextRound(TrainingRoundDto round, TrainingCheckpointReportDto aggregate)
    {
        ValidateRound(round);
        var window = ComputeWindow(round, aggregate.TotalSampleCount);
        var end = checked(window.Offset + window.Count);
        var endOfEpoch = end == aggregate.TotalSampleCount;
        var offset = checked(round.EpochOffset + (endOfEpoch ? round.EpochCount : 0));
        if (offset >= round.TotalEpochs || aggregate.RoundIndex != round.Index || aggregate.ShardIndex != -1 ||
            aggregate.SampleCount != window.Count ||
            aggregate.Encoding != (round.WritesCompact ? TrainingCheckpointEncoding.GlobalParameters : TrainingCheckpointEncoding.Complete) ||
            !IsDigest(aggregate.CheckpointSha256) || !IsDigest(aggregate.WorkloadSha256))
            throw new InvalidOperationException("The next training round requires a completed model average.");

        return new TrainingRoundDto
        {
            TaskId = round.TaskId,
            Index = checked(round.Index + 1),
            TotalEpochs = round.TotalEpochs,
            LocalEpochs = round.LocalEpochs,
            EpochOffset = offset,
            EpochCount = Math.Min(round.TotalEpochs - offset, round.LocalEpochs),
            GlobalBatchSize = round.GlobalBatchSize,
            BatchOffset = endOfEpoch ? 0 : end,
            ExpectedSourceSha256 = aggregate.CheckpointSha256,
            ExpectedWorkloadSha256 = aggregate.WorkloadSha256,
            BaseCheckpoint = round.BaseCheckpoint,
            ParameterParentSha256 = round.WritesCompact ? aggregate.SourceSha256 : null,
            ExpectedSamples = aggregate.TotalSampleCount
        };
    }

    public static void ValidateRound(TrainingRoundDto round)
    {
        if (round.TotalEpochs < 1 || round.LocalEpochs < 1 || round.Index < 0 ||
            round.EpochOffset < 0 || round.EpochOffset >= round.TotalEpochs ||
            round.EpochCount != Math.Min(round.LocalEpochs, round.TotalEpochs - round.EpochOffset) ||
            round.Workers is null || round.ExpectedSamples is <= 0 ||
            round.BaseCheckpoint is { } basis && (round.TaskId is null || string.IsNullOrWhiteSpace(basis.FileUrl) ||
                basis.Bytes < 1 || basis.Bytes > Array.MaxLength || !IsDigest(basis.Sha256)) ||
            (round.ParameterParentSha256 is not null) != (round.Index > 0 && round.BaseCheckpoint is not null) ||
            round.ParameterParentSha256 is not null && !IsDigest(round.ParameterParentSha256) ||
            round.GlobalBatchSize is < 0 || round.IsSynchronous && round.LocalEpochs != 1 ||
            (round.Index > 0 && (round.ExpectedSamples is not > 0 ||
                !IsDigest(round.ExpectedSourceSha256) || !IsDigest(round.ExpectedWorkloadSha256))))
            throw new InvalidOperationException("Training round is inconsistent.");

        if (round.GlobalBatchSize is > 0 && round.ExpectedSamples is { } size)
        {
            var batch = round.GlobalBatchSize.Value;
            var batches = 1L + (size - 1L) / batch;
            if (round.BatchOffset < 0 || round.BatchOffset >= size || round.BatchOffset % batch != 0 ||
                round.Index != round.EpochOffset * batches + round.BatchOffset / batch)
                throw new InvalidOperationException("Global training batch is out of sequence.");
        }
        else if (round.BatchOffset != 0 || round.EpochOffset != (long)round.Index * round.LocalEpochs)
            throw new InvalidOperationException("Training epoch is out of sequence.");
    }

    public static (long Batches, long OptimizerSteps) ComputeSteps(
        int samples, int epochs, int batchSize, int gradientAccumulationSteps)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(samples, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(epochs, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(batchSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(gradientAccumulationSteps, 1);

        var batches = batchSize == 0 ? 1L : 1L + (samples - 1L) / batchSize;
        return (checked(epochs * batches), checked(epochs * (1L + (batches - 1L) / gradientAccumulationSteps)));
    }

    public static bool IsDigest(string? digest) =>
        digest is { Length: 64 } && digest.AsSpan().IndexOfAnyExcept("0123456789ABCDEFabcdef") < 0;
}
