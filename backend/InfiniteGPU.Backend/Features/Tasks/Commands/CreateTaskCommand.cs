using System.Text.Json.Serialization;
using System;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Tasks.Commands;

public record CreateTaskCommand(
    string UserId,
    Guid TaskId,
    string? Name,
    string ModelUrl,
    string? OptimizerModelUrl,
    string? CheckpointUrl,
    string? EvalModelUrl,
    TaskType Type,
    bool FillBindingsViaApi,
    Guid? InitialSubtaskId,
    CreateTaskCommand.InferenceParameters? Inference,
    CreateTaskCommand.TrainingParameters? Training,
    TaskResourceRequirementsDto? Resources,
    PartitioningOptionsDto? Partitioning
)
{
    public record InferenceParameters
    {
        public IReadOnlyList<InferenceBinding> Bindings { get; init; } = Array.Empty<InferenceBinding>();

        public IReadOnlyList<OutputBinding> Outputs { get; init; } = Array.Empty<OutputBinding>();

        public record InferenceBinding(
            string TensorName,
            InferencePayloadType PayloadType,
            string? Payload,
            string? FileUrl);

        public record OutputBinding(
            string TensorName,
            InferencePayloadType PayloadType,
            string? FileFormat);
    }

    public record TrainingParameters
    {
        public int Epochs { get; init; } = 1;

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? SampleCount { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? MaxTrainingSteps { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? QuoteId { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public decimal? MaxCostUsd { get; init; }

        /// <summary>Zero means that the entire supplied tensor batch is used.</summary>
        public int BatchSize { get; init; }

        public decimal? LearningRate { get; init; }

        public int GradientAccumulationSteps { get; init; } = 1;

        public DistributedTrainingOptionsDto? Distributed { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CapturedSgdDto? CapturedSgd { get; init; }

        public IReadOnlyList<TrainingInputBinding> Inputs { get; init; } = Array.Empty<TrainingInputBinding>();

        public IReadOnlyList<TrainingOutputBinding> Outputs { get; init; } = Array.Empty<TrainingOutputBinding>();

        public record TrainingInputBinding(
            string TensorName,
            InferencePayloadType PayloadType,
            string? FileUrl);

        public record TrainingOutputBinding(
            string TensorName,
            InferencePayloadType PayloadType,
            string? FileUrl);
    }
}

