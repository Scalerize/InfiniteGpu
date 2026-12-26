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
    public bool Enabled { get; init; }
    /// <summary>Zero uses the capacity of the eligible PCs. A positive value imposes an additional ceiling.</summary>
    public long TargetStageMemoryBytes { get; init; }
    /// <summary>Zero selects a feasible partition count automatically.</summary>
    public int RequestedStageCount { get; init; }
    public int MicroBatchCount { get; init; } = 1;
    public int WarmReplicaCount { get; init; }
}

/// <summary>A public Hub graph at an immutable revision. No authorization data or URL is accepted.</summary>
public sealed record OnnxPackageDto(string Repository, string Revision, string File, long GraphBytes,
    string? Digest, long WeightBytes)
{
    public const string MetadataKey = "onnxpackage";
    public const int MaxGraphBytes = 128 << 20;
}

/// <summary>Limits for a disk-backed compiler or a worker assembling a pinned stage.</summary>
public sealed record OnnxCompilationDto(long MaxStageModelBytes, int MaxStages,
    OnnxPackageDto? Package = null, long MaxTransferBytes = 0);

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
