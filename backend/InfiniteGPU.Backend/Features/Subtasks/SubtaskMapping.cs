using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Subtasks;

internal static class SubtaskMapping
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static SubtaskDto CreateDto(Subtask subtask, bool isRequestorView = false, bool compact = false,
        decimal? requesterDebit = null, bool allowIterationReuse = false)
    {
        var task = subtask.Task ?? throw new InvalidOperationException("Subtask.Task must be included");
        // Only this provider sees a hardware requirement arising from the current grant.
        // Do not change the stored job, the owner's budget or a subsequent assignment.
        var state = isRequestorView ? null : subtask.ExecutionStateJson;
        bool gpu = state?.StartsWith(AutomaticOnnx.PinnedGpuPrefix, StringComparison.Ordinal) == true;
        bool npu = state?.StartsWith(AutomaticOnnx.PinnedNpuPrefix, StringComparison.Ordinal) == true;
        var spec = ParseExecutionSpec(subtask.ExecutionSpecJson, subtask.OnnxModelBlobUri, compact,
            !isRequestorView && allowIterationReuse,
            !isRequestorView && KernelProfileDto.ReservesAccelerator(task.RequiresGpu, task.RequiresNpu, task.RequiredVideoMemoryBytes),
            !isRequestorView && !compact && subtask.AssignedProviderId != null);

        return new SubtaskDto
        {
            Id = subtask.Id,
            TaskId = task.Id,
            TaskType = task.Type,
            Status = subtask.Status,
            Progress = subtask.Progress,
            TaskGraphPartitionId = subtask.BatchGroupId,
            PartitionKey = spec?.Partition?.PartitionKey ?? (subtask.BatchGroupId.HasValue
                ? $"{subtask.BatchGroupId:N}:{subtask.ShardIndex}"
                : null),
            IsPartitionReady = true,
            Partition = spec?.Partition ?? (subtask.BatchGroupId.HasValue
                ? new SubtaskDto.PartitionDto
                {
                    PartitionKey = $"{subtask.BatchGroupId:N}:{subtask.ShardIndex}",
                    TopologyLevel = 0,
                    IsTerminal = true,
                    PendingDependencyCount = 0
                }
                : null),
            ParametersJson = subtask.Params,
            AssignedProviderId = isRequestorView ? null : subtask.AssignedProviderId,
            DeviceId = isRequestorView ? null : subtask.DeviceId,
            ExecutionSpec = spec,
            ExecutionState = ParseExecutionState(subtask.ExecutionStateJson, gpu || npu),
            ResourceRequirements = new AssignedResourcesDto
            {
                RamBytes = checked(subtask.RequiredRamBytes + (gpu || npu ? OnnxMemory.AcceleratorOverhead : 0)),
                VideoMemoryBytes = gpu ? subtask.RequiredRamBytes : subtask.RequiredVideoMemoryBytes,
                DiskBytes = subtask.RequiredDiskBytes,
                MinimumComputeTops = subtask.RequiredComputeTops,
                MinimumNetworkMbps = subtask.RequiredNetworkMbps,
                RequiresGpu = subtask.RequiresGpu || gpu,
                RequiresNpu = subtask.RequiresNpu || npu,
                SafetyFactor = subtask.ResourceSafetyFactor
            },
            EstimatedEarnings = isRequestorView ? null : subtask.CostUsd ?? 0,
            DurationSeconds = subtask.DurationSeconds,
            CostUsd = isRequestorView ? requesterDebit ?? subtask.CostUsd * 1.2m : subtask.CostUsd,
            CreatedAtUtc = subtask.CreatedAt,
            AssignedAtUtc = subtask.AssignedAt,
            StartedAtUtc = subtask.StartedAt,
            CompletedAtUtc = subtask.CompletedAt,
            FailedAtUtc = subtask.FailedAtUtc,
            FailureReason = subtask.FailureReason,
            LastHeartbeatAtUtc = subtask.LastHeartbeatAtUtc,
            NextHeartbeatDueAtUtc = subtask.NextHeartbeatDueAtUtc,
            LastCommandAtUtc = subtask.LastCommandAtUtc,
            RequiresReassignment = subtask.RequiresReassignment,
            ReassignmentRequestedAtUtc = subtask.ReassignmentRequestedAtUtc,
            OnnxModel = BuildOnnxModelMetadata(subtask, task),
            Timeline = BuildTimeline(subtask),
            ConcurrencyToken = EncodeRowVersion(subtask.RowVersion),
            InputArtifacts = compact ? [] : BuildInputArtifacts(task),
            OutputArtifacts = ParseOutputArtifacts(subtask.ResultsJson)
        };
    }

    private static OnnxModelMetadataDto BuildOnnxModelMetadata(Subtask subtask, Data.Entities.Task task)
    {
        return new OnnxModelMetadataDto
        {
            BlobUri = subtask.OnnxModelBlobUri,
            ReadUri = subtask.OnnxModelBlobUri,
            ResolvedReadUri = subtask.OnnxModelBlobUri
        };
    }

    private static IReadOnlyList<SubtaskTimelineEventDto> BuildTimeline(Subtask subtask)
    {
        if (subtask.TimelineEvents is null || subtask.TimelineEvents.Count == 0)
        {
            return Array.Empty<SubtaskTimelineEventDto>();
        }

        return subtask.TimelineEvents
            .OrderByDescending(e => e.CreatedAtUtc)
            .Select(e => new SubtaskTimelineEventDto
            {
                Id = e.Id,
                EventType = e.EventType,
                Message = e.Message,
                MetadataJson = e.MetadataJson,
                CreatedAtUtc = e.CreatedAtUtc
            })
            .ToArray();
    }

    private static SubtaskDto.ExecutionSpecDto? ParseExecutionSpec(string? executionSpecJson, string? onnxModelBlobUri,
        bool compact, bool allowIterationReuse, bool compilerRequiresAccelerator, bool providerAssignment)
    {
        ExecutionSpecModel? spec = null;

        if (!string.IsNullOrWhiteSpace(executionSpecJson))
        {
            try
            {
                spec = JsonSerializer.Deserialize<ExecutionSpecModel>(executionSpecJson, JsonOptions);
            }
            catch (JsonException)
            {
                // Ignore parsing errors and use fallback
            }
        }

        // If we have a model URI from either source, create an ExecutionSpec
        var modelUrl = spec?.OnnxModelUrl ?? onnxModelBlobUri;
        if (string.IsNullOrWhiteSpace(modelUrl) && spec is null)
        {
            return null;
        }

        return new SubtaskDto.ExecutionSpecDto
        {
            RunMode = spec?.RunMode ?? "inference",
            Language = spec?.Language,
            OnnxModelUrl = modelUrl,
            ResolvedOnnxModelUri = modelUrl,
            ExpectedModelSha256 = spec?.ExpectedModelSha256,
            InputTensorShape = spec?.InputTensorShape,
            OptimizerModelUrl = spec?.OptimizerModelUrl,
            CapturedSgd = compact ? null : spec?.CapturedSgd,
            SgdBatch = compact ? null : spec?.SgdBatch,
            CheckpointUrl = spec?.CheckpointUrl,
            EvalModelUrl = spec?.EvalModelUrl,
            CheckpointShardUrls = compact ? [] : spec?.CheckpointShardUrls ?? [],
            TrainingRound = compact && spec?.TrainingRound is { } round ? round with { Workers = [] } : spec?.TrainingRound,
            TrainConfig = spec?.TrainConfig is null
                ? null
                : new SubtaskDto.ExecutionSpecDto.TrainConfigDto
                {
                    Epochs = spec.TrainConfig.Epochs,
                    BatchSize = spec.TrainConfig.BatchSize,
                    LearningRate = spec.TrainConfig.LearningRate,
                    GradientAccumulationSteps = spec.TrainConfig.GradientAccumulationSteps,
                    Distributed = spec.TrainConfig.Distributed
                },
            Shard = spec?.Shard is not null
                ? new SubtaskDto.ExecutionSpecDto.ShardDescriptorDto
                {
                    Index = spec.Shard.Index,
                    Count = spec.Shard.Count,
                    Fraction = spec.Shard.Fraction
                }
                : null,
            Partitioning = spec?.Partitioning,
            Compilation = spec?.Compilation,
            KernelProfile = spec?.KernelProfile,
            PortableProfile = spec?.PortableProfile,
            RegionReuse = providerAssignment ? spec?.RegionReuse : null,
            RegionPhase = spec?.RegionPhase,
            Partition = spec?.Partition,
            SliceInputNames = spec?.SliceInputNames ?? Array.Empty<string>(),
            CanReplicateInputs = spec is { RunMode: "compile", Partitioning.Enabled: true } &&
                (spec.Partitioning.MicroBatchCount > 1 || spec.Compilation?.CanChooseBatches == true),
            AllowIterationReuse = allowIterationReuse && spec?.RunMode == "compile",
            CompilerRequiresAccelerator = compilerRequiresAccelerator && spec?.RunMode == "compile",
            SliceInputs = spec?.SliceInputs ?? false
        };
    }

    private static SubtaskDto.ExecutionStateDto? ParseExecutionState(string? executionStateJson, bool pinned)
    {
        if (string.IsNullOrWhiteSpace(executionStateJson))
        {
            return null;
        }

        try
        {
            var state = JsonSerializer.Deserialize<ExecutionStateModel>(executionStateJson, JsonOptions);
            if (state is null)
            {
                return null;
            }

            return new SubtaskDto.ExecutionStateDto
            {
                AutomaticOnnx = pinned ? null : state.AutomaticOnnx,
                Phase = state.Phase ?? "pending",
                Message = state.Message,
                ProviderUserId = state.ProviderUserId,
                OnnxModelReady = state.OnnxModelReady,
                WebGpuPreferred = state.WebGpuPreferred,
                ExtendedMetadata = state.ExtendedMetadata
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<SubtaskDto.InputArtifactDto> BuildInputArtifacts(Data.Entities.Task task)
    {
        var artifacts = new List<SubtaskDto.InputArtifactDto>();

        if (task.Type == TaskType.Train)
        {
             if (!string.IsNullOrEmpty(task.OnnxModelBlobUri))
                artifacts.Add(new SubtaskDto.InputArtifactDto { TensorName = "Training Model", FileUrl = task.OnnxModelBlobUri, PayloadType = "Binary" });
             if (!string.IsNullOrEmpty(task.OptimizerModelBlobUri))
                artifacts.Add(new SubtaskDto.InputArtifactDto { TensorName = "Optimizer Model", FileUrl = task.OptimizerModelBlobUri, PayloadType = "Binary" });
             if (!string.IsNullOrEmpty(task.CheckpointBlobUri))
                artifacts.Add(new SubtaskDto.InputArtifactDto { TensorName = "Checkpoint", FileUrl = task.CheckpointBlobUri, PayloadType = "Binary" });
             if (!string.IsNullOrEmpty(task.EvalModelBlobUri))
                artifacts.Add(new SubtaskDto.InputArtifactDto { TensorName = "Eval Model", FileUrl = task.EvalModelBlobUri, PayloadType = "Binary" });
        }

        if (task.InferenceBindings != null && task.InferenceBindings.Count > 0)
        {
            artifacts.AddRange(task.InferenceBindings
                .Where(b => !string.IsNullOrWhiteSpace(b.FileUrl) || !string.IsNullOrWhiteSpace(b.Payload))
                .Select(binding => new SubtaskDto.InputArtifactDto
                {
                    TensorName = binding.TensorName,
                    PayloadType = binding.PayloadType.ToString(),
                    FileUrl = binding.FileUrl,
                    Payload = string.IsNullOrWhiteSpace(binding.FileUrl) ? binding.Payload : null
                }));
        }

        return artifacts;
    }

    private static IReadOnlyList<SubtaskDto.OutputArtifactDto> ParseOutputArtifacts(string? resultsJson)
    {
        if (string.IsNullOrWhiteSpace(resultsJson))
        {
            return Array.Empty<SubtaskDto.OutputArtifactDto>();
        }

        try
        {
            var result = JsonSerializer.Deserialize<SubtaskResultModel>(resultsJson, JsonOptions);
            if (result?.Outputs == null || result.Outputs.Count == 0)
            {
                return Array.Empty<SubtaskDto.OutputArtifactDto>();
            }

            return result.Outputs
                .Where(o => !string.IsNullOrWhiteSpace(o.FileUrl) || o.Payload != null)
                .Select(output => new SubtaskDto.OutputArtifactDto
                {
                    TensorName = output.TensorName ?? string.Empty,
                    FileUrl = output.FileUrl,
                    FileFormat = output.Format,
                    Sha256 = output.Sha256,
                    Training = output.Training,
                    PayloadType = output.PayloadType,
                    Payload = string.IsNullOrWhiteSpace(output.FileUrl) ? output.Payload : null
                })
                .ToArray();
        }
        catch (JsonException)
        {
            return Array.Empty<SubtaskDto.OutputArtifactDto>();
        }
    }

    private static string EncodeRowVersion(byte[]? rowVersion) =>
        rowVersion is { Length: > 0 } ? Convert.ToBase64String(rowVersion) : string.Empty;

    private sealed class ExecutionSpecModel
    {
        public string? RunMode { get; set; }
        public LanguageStageDto? Language { get; set; }

        public string? OnnxModelUrl { get; set; }
        public string? ExpectedModelSha256 { get; set; }

        public string? OptimizerModelUrl { get; set; }

        public string? CheckpointUrl { get; set; }

        public string? EvalModelUrl { get; set; }
        public IReadOnlyList<string>? CheckpointShardUrls { get; set; }

        public int[]? InputTensorShape { get; set; }

        public TrainConfigModel? TrainConfig { get; set; }
        public TrainingRoundDto? TrainingRound { get; set; }
        public CapturedSgdDto? CapturedSgd { get; set; }
        public SgdMicroBatchDto? SgdBatch { get; set; }
        public IReadOnlyList<string>? SliceInputNames { get; set; }

        public ShardDescriptorModel? Shard { get; set; }

        public PartitioningOptionsDto? Partitioning { get; set; }
        public OnnxCompilationDto? Compilation { get; set; }
        public KernelProfileDto? KernelProfile { get; set; }
        public string? PortableProfile { get; set; }
        public RegionReuseDto? RegionReuse { get; set; }
        public string? RegionPhase { get; set; }
        public SubtaskDto.PartitionDto? Partition { get; set; }
        public bool SliceInputs { get; set; }

        public sealed class TrainConfigModel
        {
            public int? Epochs { get; set; }
            public int? BatchSize { get; set; }
            public decimal? LearningRate { get; set; }
            public int? GradientAccumulationSteps { get; set; }
            public DistributedTrainingOptionsDto? Distributed { get; set; }
        }


        public sealed class ShardDescriptorModel
        {
            public int Index { get; set; }

            public int Count { get; set; }

            public decimal Fraction { get; set; }
        }
    }

    private sealed class ExecutionStateModel
    {
        public AutomaticOnnxDto? AutomaticOnnx { get; set; }
        public string? Phase { get; set; }
        public string? Message { get; set; }
        public string? ProviderUserId { get; set; }
        public bool? OnnxModelReady { get; set; }
        public bool? WebGpuPreferred { get; set; }
        public IDictionary<string, object?>? ExtendedMetadata { get; set; }
    }

    private sealed class AssignmentHistoryEntryModel
    {
        public string? ProviderUserId { get; set; }
        public DateTime AssignedAtUtc { get; set; }
        public DateTime? StartedAtUtc { get; set; }
        public DateTime? CompletedAtUtc { get; set; }
        public DateTime? FailedAtUtc { get; set; }
        public DateTime? LastHeartbeatAtUtc { get; set; }
        public string? Status { get; set; }
        public string? Notes { get; set; }
    }

    private sealed class SubtaskResultModel
    {
        public Guid SubtaskId { get; set; }
        public DateTime CompletedAtUtc { get; set; }
        public ResultMetricsModel? Metrics { get; set; }
        public List<OutputArtifactModel>? Outputs { get; set; }
    }

    private sealed class ResultMetricsModel
    {
        public double DurationSeconds { get; set; }
        public decimal CostUsd { get; set; }
        public string? Device { get; set; }
    }

    private sealed class OutputArtifactModel
    {
        public TrainingCheckpointReportDto? Training { get; set; }
        public string? Sha256 { get; set; }
        public string? TensorName { get; set; }
        public string? FileUrl { get; set; }
        public string? Format { get; set; }
        public string? Payload { get; set; }

        public InferencePayloadType PayloadType { get; set; }
    }
}

