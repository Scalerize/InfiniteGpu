namespace InfiniteGPU.Contracts.Models;

public sealed record AutomaticOnnxDto(bool Gpu, bool Npu);

public sealed class SubtaskDto
{
    public Guid Id { get; init; }

    public Guid TaskId { get; init; }

    public TaskType TaskType { get; init; }

    public SubtaskStatus Status { get; init; }

    public int Progress { get; init; }

    public Guid? TaskGraphPartitionId { get; init; }

    public string? PartitionKey { get; init; }

    public bool IsPartitionReady { get; init; }

    public string ParametersJson { get; init; } = string.Empty;

    public string? AssignedProviderId { get; init; }

    public Guid? DeviceId { get; init; }

    public ExecutionSpecDto? ExecutionSpec { get; init; }

    public ExecutionStateDto? ExecutionState { get; init; }

    public PartitionDto? Partition { get; init; }

    public decimal? EstimatedEarnings { get; init; }

    public double? DurationSeconds { get; init; }

    public decimal? CostUsd { get; init; }

    public AssignedResourcesDto ResourceRequirements { get; init; } = new();

    public string? ExecutionArtifactsUrl { get; init; }

    public IReadOnlyList<string> UpstreamArtifactUris { get; init; } = Array.Empty<string>();

    public string? OutputArtifactBundleUri { get; init; }

    public DateTime CreatedAtUtc { get; init; }

    public DateTime? AssignedAtUtc { get; init; }

    public DateTime? StartedAtUtc { get; init; }

    public DateTime? CompletedAtUtc { get; init; }

    public DateTime? FailedAtUtc { get; init; }

    public string? FailureReason { get; init; }

    public DateTime? LastHeartbeatAtUtc { get; init; }

    public DateTime? NextHeartbeatDueAtUtc { get; init; }

    public DateTime? LastCommandAtUtc { get; init; }

    public DateTime? ExecutionSpecRefreshedAtUtc { get; init; }

    public DateTime? ExecutionSpecExpiresAtUtc { get; init; }

    public string? ExecutionSpecResolvedUri { get; init; }

    public bool RequiresReassignment { get; init; }

    public DateTime? ReassignmentRequestedAtUtc { get; init; }

    public int OnnxSpecVersion { get; init; }

    public string? OnnxSpecJson { get; init; }

    public string? OnnxSpecSha256 { get; init; }

    public OnnxModelMetadataDto OnnxModel { get; init; } = new();

    public IReadOnlyList<AssignmentHistoryEntryDto> AssignmentHistory { get; init; } = Array.Empty<AssignmentHistoryEntryDto>();

    public IReadOnlyList<SubtaskTimelineEventDto> Timeline { get; init; } = Array.Empty<SubtaskTimelineEventDto>();

    public string ConcurrencyToken { get; init; } = string.Empty;

    public IReadOnlyList<InputArtifactDto> InputArtifacts { get; init; } = Array.Empty<InputArtifactDto>();

    public IReadOnlyList<OutputArtifactDto> OutputArtifacts { get; init; } = Array.Empty<OutputArtifactDto>();

    public sealed class InputArtifactDto
    {
        public string TensorName { get; init; } = string.Empty;
        
        public string PayloadType { get; init; } = string.Empty;
        
        public string? FileUrl { get; init; }
        
        public string? Payload { get; init; }
    }

    public sealed class OutputArtifactDto
    {
        public TrainingCheckpointReportDto? Training { get; init; }
        public string? Sha256 { get; init; }
        public string TensorName { get; init; } = string.Empty;
        
        public string? FileUrl { get; init; }
        
        public string? FileFormat { get; init; }
        
        public string? Payload { get; init; }
        public InferencePayloadType PayloadType { get; init; }
    }

    public sealed class PartitionDto
    {
        public string PartitionKey { get; init; } = string.Empty;

        public int TopologyLevel { get; init; }

        public bool IsTerminal { get; init; }

        public int PendingDependencyCount { get; init; }

        public IReadOnlyList<string> InputPartitionKeys { get; init; } = Array.Empty<string>();

        public IReadOnlyList<string> OutputNames { get; init; } = Array.Empty<string>();
    }

    public sealed class ExecutionSpecDto
    {
        public string RunMode { get; init; } = "inference";
        public LanguageStageDto? Language { get; init; }

        public string? OnnxModelUrl { get; init; }

        public string? ResolvedOnnxModelUri { get; init; }
        public string? ExpectedModelSha256 { get; init; }

        public string? RefreshToken { get; init; }

        public DateTime? RefreshedAtUtc { get; init; }

        public DateTime? ExpiresAtUtc { get; init; }

        public int[]? InputTensorShape { get; init; }

        public TrainConfigDto? TrainConfig { get; init; }

        public TrainingRoundDto? TrainingRound { get; init; }

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public CapturedSgdDto? CapturedSgd { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public SgdMicroBatchDto? SgdBatch { get; init; }

        public InferenceConfigDto? InferenceConfig { get; init; }

        public ShardDescriptorDto? Shard { get; init; }
        public bool SliceInputs { get; init; }
        public IReadOnlyList<string> SliceInputNames { get; init; } = Array.Empty<string>();
        /// <summary>The compiler may distinguish shared inputs from batched rows in its submission.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool CanReplicateInputs { get; init; }
        /// <summary>The compiler may reuse one bounded iteration program across consecutive stages.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool AllowIterationReuse { get; init; }
        /// <summary>The compiler uses CPU, but the eventual executors have an accelerator reservation.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool CompilerRequiresAccelerator { get; init; }
        public PartitioningOptionsDto? Partitioning { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public OnnxCompilationDto? Compilation { get; init; }
        public KernelProfileDto? KernelProfile { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? PortableProfile { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public RegionReuseDto? RegionReuse { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? RegionPhase { get; init; }
        public PartitionDto? Partition { get; init; }
        public string? OptimizerModelUrl { get; set; }
        public string? CheckpointUrl { get; set; }
        public string? EvalModelUrl { get; set; }
        public IReadOnlyList<string> CheckpointShardUrls { get; init; } = Array.Empty<string>();

        public sealed class TrainConfigDto
        {
            public int? Epochs { get; init; }

            public int? BatchSize { get; init; }

            public decimal? LearningRate { get; init; }

            public int? GradientAccumulationSteps { get; init; }

            public DistributedTrainingOptionsDto? Distributed { get; init; }
        }

        public sealed class InferenceConfigDto
        {
            public string? PromptTemplate { get; init; }

            public int? MaxTokens { get; init; }
        }

        public sealed class ShardDescriptorDto
        {
            public int Index { get; init; }

            public int Count { get; init; }

            public decimal Fraction { get; init; }
        }
    }

    public sealed class ExecutionStateDto
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public AutomaticOnnxDto? AutomaticOnnx { get; init; }

        public string Phase { get; init; } = "pending";

        public string? Message { get; init; }

        public string? ProviderUserId { get; init; }

        public bool? OnnxModelReady { get; init; }

        public bool? WebGpuPreferred { get; init; }

        public IDictionary<string, object?>? ExtendedMetadata { get; init; }
    }

}
