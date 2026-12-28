namespace InfiniteGPU.Contracts.Models;

/// <summary>One Local-SGD interval or one global mini-batch for synchronous SGD.</summary>
public sealed record TrainingRoundDto
{
    /// <summary>Scope for a reusable local process. Missing values keep legacy jobs in single-use processes.</summary>
    public Guid? TaskId { get; init; }
    public int Index { get; init; }
    public int EpochOffset { get; init; }
    public int EpochCount { get; init; }
    public int TotalEpochs { get; init; }
    public int LocalEpochs { get; init; }
    /// <summary>Null for Local-SGD. Zero denotes a full-dataset update. Positive values are global batch sizes.</summary>
    public int? GlobalBatchSize { get; init; }
    public int BatchOffset { get; init; }
    public int? ExpectedSamples { get; init; }
    public string? ExpectedSourceSha256 { get; init; }
    public string? ExpectedWorkloadSha256 { get; init; }
    /// <summary>Original immutable checkpoint used to rehydrate a compact intermediate model.</summary>
    public TrainingBaseCheckpoint? BaseCheckpoint { get; init; }
    /// <summary>Source digest embedded by the previous reduction. Null when the source is a complete ORT file.</summary>
    public string? ParameterParentSha256 { get; init; }

    /// <summary>Only present on the aggregator. Ordered exactly as CheckpointShardUrls.</summary>
    public IReadOnlyList<TrainingCheckpointReportDto> Workers { get; init; } = [];

    public bool IsSynchronous => GlobalBatchSize.HasValue;
    public bool IsFinal => (long)EpochOffset + EpochCount == TotalEpochs &&
        (GlobalBatchSize is null or 0 || ExpectedSamples is { } size && (long)BatchOffset + GlobalBatchSize.Value >= size);

    public bool WritesCompact => BaseCheckpoint is not null && !IsFinal;
}

public sealed record TrainingBaseCheckpoint(string FileUrl, string Sha256, long Bytes);

/// <summary>
/// Metadata bound to the checkpoint output. SampleCount counts distinct samples, not optimizer updates.
/// A shard index of -1 denotes a global checkpoint.
/// </summary>
public sealed record TrainingCheckpointReportDto
{
    public string Encoding { get; init; } = TrainingCheckpointEncoding.Complete;
    public required int RoundIndex { get; init; }
    public required int ShardIndex { get; init; }
    public required int SampleCount { get; init; }
    public required int TotalSampleCount { get; init; }
    public required long BatchCount { get; init; }
    public required long OptimizerSteps { get; init; }
    public required double MeanLoss { get; init; }
    public required string SourceSha256 { get; init; }
    public required string GraphSha256 { get; init; }
    public required string WorkloadSha256 { get; init; }
    public required string CheckpointSha256 { get; init; }
    public required long CheckpointBytes { get; init; }
    /// <summary>FP32 trainable vector in optimizer order, independent of the container encoding.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TrainableSha256 { get; init; }
    /// <summary>Nonzero only when the runtime can restore from a frozen base plus a trainable vector.</summary>
    public long ReusableBaseBytes { get; init; }
}

public static class TrainingCheckpointEncoding
{
    public const string Complete = "ort-checkpoint";
    public const string TrainableParameters = "trainable-f32-v1";
    public const string GlobalParameters = "global-f32-v1";
    public const int HeaderBytes = 80;
}
