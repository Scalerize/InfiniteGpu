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
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GraphWorkloadDto? Work { get; init; }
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
