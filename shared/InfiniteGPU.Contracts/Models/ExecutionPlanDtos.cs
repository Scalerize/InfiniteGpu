namespace InfiniteGPU.Contracts.Models;

public enum ExecutionPlanStatus
{
    Compiling = 0,
    Ready = 1,
    Running = 2,
    Completed = 3,
    Failed = 4
}

public sealed class PartitioningOptionsDto
{
    public const string TensorMarker = "\"tensorParallel\":true";
    public bool CanSplitTensor(int maxStages, int maxRuns)
    {
        int branches = RequestedStageCount == 0 ? 2 : RequestedStageCount;
        return Enabled && branches is >= 2 and <= 4 && branches < maxStages &&
            MicroBatchCount > 0 && (long)(branches + 1) * MicroBatchCount <= maxRuns;
    }

    public bool Enabled { get; init; }
    /// <summary>Zero uses the capacity of the eligible PCs. A positive value imposes an additional ceiling.</summary>
    public long TargetStageMemoryBytes { get; init; }
    /// <summary>Zero selects a feasible partition count automatically.</summary>
    public int RequestedStageCount { get; init; }
    /// <summary>Split an operator across independent workers. RequestedStageCount then counts its
    /// branches (two to four, default two), excluding any preparation and reduction stages.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool TensorParallel { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public GuidancePreference Guidance { get; init; }
    public int MicroBatchCount { get; init; } = 1;
    public int WarmReplicaCount { get; init; }
}

/// <summary>A public Hub graph at an immutable revision. No authorization data or URL is accepted.</summary>
public sealed record OnnxPackageDto(string Repository, string Revision, string File, long GraphBytes,
    string? Digest, long WeightBytes)
{
    /// <summary>The graph was captured locally. All its external parameters must bind by name to public SafeTensors.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Captured { get; init; }
    /// <summary>Optional pinned owner/repo@commit/file references for the generated adapter slots, in order.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? WeightOrigins { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TokenDecoder? TextDecoder { get; init; }
    public const string DecoderMarker = "\"textDecoder\":{";
    public const string CaptureMarker = "\"captured\":true";
    public const string MetadataKey = "onnxpackage";
    public const int MaxGraphBytes = 128 << 20;
}

/// <summary>Limits for a disk-backed compiler or a worker assembling a pinned stage.</summary>
public sealed record OnnxCompilationDto(long MaxStageModelBytes, int MaxStages,
    OnnxPackageDto? Package = null, long MaxTransferBytes = 0)
{
    /// <summary>Wire limit for one mean loss and all trainable gradients. Only set for a distributed SGD barrier.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxGradientContributionBytes { get; init; }

    // Supplied by the server only for an implicit, single-request compilation.
    // Missing limits preserve the exact batch count of every older contract.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxAutoMicroBatches { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxStageRuns { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanChooseBatches => MaxAutoMicroBatches is >= 2 and <= 1024 && MaxStageRuns is >= 2 and <= 4096;

    public static int BatchWindow(int batches, int roots)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batches);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(roots);
        return Math.Min(batches, Math.Clamp(32 / roots, 1, 8));
    }
}

public sealed class DistributedTrainingOptionsDto
{
    public bool Enabled { get; init; }
    public int WorkerCount { get; init; } = 1;
    public int LocalEpochs { get; init; } = 1;
    public string AggregationStrategy { get; init; } = "local-sgd";
}

public sealed class ExecutionPlanSubmissionDto
{
    public Guid TaskId { get; init; }
    public Guid CompilerSubtaskId { get; init; }
    public Guid LeaseId { get; init; }
    public string SourceModelSha256 { get; init; } = string.Empty;
    /// <summary>Source requirements read by the compiler before creating any stages.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public KernelProfileDto? SourceKernelProfile { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? TrainingSamples { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TrainingWorkloadSha256 { get; init; }
    /// <summary>Original feeds sliced across microbatches. Null retains the all-feeds contract.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SliceInputNames { get; init; }
    public int MicroBatchCount { get; init; } = 1;
    public IReadOnlyList<ExecutionStageSubmissionDto> Stages { get; init; } = Array.Empty<ExecutionStageSubmissionDto>();
}

public sealed class ExecutionStageSubmissionDto
{
    public int Index { get; init; }
    public int TopologyLevel { get; init; }
    public string ModelBlobUri { get; init; } = string.Empty;
    public string ModelSha256 { get; init; } = string.Empty;
    public long ModelSizeBytes { get; init; }
    public long EstimatedPeakMemoryBytes { get; init; }
    public IReadOnlyList<string> InputNames { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> OutputNames { get; init; } = Array.Empty<string>();
    public IReadOnlyList<int> PredecessorIndices { get; init; } = Array.Empty<int>();
    public bool IsTerminal { get; init; }
}
