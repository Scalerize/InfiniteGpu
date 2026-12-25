using InfiniteGPU.Backend.Features.Inference.Application;
using Microsoft.Extensions.Options;
using FluentValidation;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Tasks.Validators;

public class CreateTaskCommandValidator : AbstractValidator<CreateTaskCommand>
{
    public CreateTaskCommandValidator(IOptions<InferenceOptions>? options = null)
    {
        var limits = options?.Value ?? new InferenceOptions();

        RuleFor(x => x.UserId)
            .NotEmpty().WithMessage("UserId is required.");

        RuleFor(x => x.Type)
            .IsInEnum().WithMessage("Invalid task type.");

        RuleFor(x => x.TaskId)
            .Must(id => id != Guid.Empty).WithMessage("Task ID must be a non-empty GUID.");

        RuleFor(x => x.FillBindingsViaApi)
            .NotNull();

        RuleFor(x => x.ModelUrl)
            .NotEmpty().WithMessage("Model URL is required.")
            .Must((c, uri) => ValidAddress(c, uri, TaskUploadFileType.Model, "model")).WithMessage("Use the uploaded model for this task.")
            .MaximumLength(2048).WithMessage("Model URL is too long.");

        RuleFor(x => x.Inference)
            .Must((command, inference) => command.Type != TaskType.Inference || inference is not null)
            .WithMessage("Inference parameters are required for inference tasks.");

        RuleFor(x => x.Training)
            .Must((command, training) => command.Type != TaskType.Train || training is not null)
            .WithMessage("Training parameters are required for training tasks.");

        RuleFor(command => command.FillBindingsViaApi).Equal(false)
            .When(command => command.Type == TaskType.Train)
            .WithMessage("A training job requires an uploaded dataset.");

        When(command => command.Type == TaskType.Train && command.Training is not null, () =>
        {
            RuleFor(command => command.OptimizerModelUrl)
                .NotEmpty().WithMessage("Optimizer model URL is required for training tasks.")
                .Must((c, uri) => ValidAddress(c, uri, TaskUploadFileType.Model, "optimizer")).WithMessage("Optimizer model URL is invalid.");
            RuleFor(command => command.CheckpointUrl)
                .NotEmpty().WithMessage("Checkpoint URL is required for training tasks.")
                .Must((c, uri) => ValidAddress(c, uri, TaskUploadFileType.Model, "checkpoint")).WithMessage("Checkpoint URL is invalid.");
            RuleFor(command => command.Training!.Epochs)
                .InclusiveBetween(1, limits.MaxEpochs);
            RuleFor(command => command.Training!.BatchSize)
                .GreaterThanOrEqualTo(0);
            RuleFor(command => command.Training!.LearningRate)
                .InclusiveBetween(0.0000000001m, 1m).When(command => command.Training!.LearningRate.HasValue);
            RuleFor(command => command.Training!.GradientAccumulationSteps)
                .InclusiveBetween(1, limits.MaxGradientAccumulationSteps);
            RuleFor(command => command.Training!.Inputs)
                .NotEmpty().WithMessage("At least one training input is required.");
            RuleFor(command => command.Training!.Outputs)
                .NotEmpty().WithMessage("At least one training target is required.");
            RuleFor(command => command.Training!.Distributed!.WorkerCount)
                .InclusiveBetween(2, limits.MaxTrainingWorkers)
                .When(command => command.Training?.Distributed?.Enabled == true);
            RuleFor(command => command.Training!.Distributed!.LocalEpochs)
                .InclusiveBetween(1, limits.MaxLocalEpochs)
                .When(command => command.Training?.Distributed?.Enabled == true);
            RuleFor(command => command.Training!.Distributed!.AggregationStrategy)
                .Must(value => value is "synchronous-sgd" or "local-sgd")
                .When(command => command.Training?.Distributed?.Enabled == true)
                .WithMessage("Use local-sgd or synchronous-sgd.");
            RuleFor(command => command.Training!)
                .Must(t => t.Distributed!.LocalEpochs == 1 && t.GradientAccumulationSteps == 1 &&
                    t.LearningRate > 0 && (t.BatchSize == 0 || t.BatchSize >= t.Distributed.WorkerCount))
                .When(c => c.Training?.Distributed is { Enabled: true, AggregationStrategy: "synchronous-sgd" })
                .WithMessage("Synchronous SGD needs one local step, a learning rate and a global batch covering the workers.");
            RuleFor(c => c.Training!)
                .Must(t => t.Inputs is { Count: > 0 and <= 128 } && t.Outputs is { Count: > 0 and <= 124 } &&
                    Unique(t.Inputs.Select(x => x?.TensorName)) && Unique(t.Outputs.Select(x => x?.TensorName)))
                .WithMessage("Use distinct tensor names for the training inputs and targets.");
            RuleFor(c => c.Training!)
                .Must((c, t) => t.Inputs != null && t.Outputs != null &&
                    t.Inputs.All(x => x != null && ValidAddress(c, x.FileUrl, TaskUploadFileType.Input, x.TensorName)) &&
                    t.Outputs.All(x => x != null && (ValidAddress(c, x.FileUrl, TaskUploadFileType.Input, "target_" + x.TensorName)
                        || ValidAddress(c, x.FileUrl, TaskUploadFileType.Input, x.TensorName))))
                .WithMessage("Training tensors must use files uploaded for this task.");
            RuleFor(c => c.Resources)
                .Must(r => r is not { RequiresGpu: true } and not { RequiresNpu: true })
                .WithMessage("ONNX training requires a CPU worker.");
        });

        RuleFor(c => c.EvalModelUrl)
            .Must((c, uri) => string.IsNullOrEmpty(uri) || ValidAddress(c, uri, TaskUploadFileType.Model, "eval"))
            .WithMessage("Invalid evaluation model.");
        RuleFor(c => c.Training).Null().When(c => c.Type != TaskType.Train);
        RuleFor(c => c).Must(c => c.Type == TaskType.Train ||
            (string.IsNullOrEmpty(c.OptimizerModelUrl) && string.IsNullOrEmpty(c.CheckpointUrl) && string.IsNullOrEmpty(c.EvalModelUrl)))
            .WithMessage("Only training jobs can specify training artifacts.");

        RuleFor(c => c.Inference!)
            .Must((c, inference) => inference.Bindings is { Count: <= 252 } && inference.Outputs is { Count: <= 1024 } &&
                Unique(inference.Bindings.Select(x => x?.TensorName)) && Unique(inference.Outputs.Select(x => x?.TensorName)) &&
                inference.Bindings.All(b => string.IsNullOrEmpty(b.FileUrl) ||
                    (!c.FillBindingsViaApi && ValidAddress(c, b.FileUrl, TaskUploadFileType.Input, b.TensorName))))
            .When(c => c.Inference != null)
            .WithMessage("Invalid inference binding names, counts or uploaded files.");

        When(command => command.Resources is not null, () =>
        {
            RuleFor(command => command.Resources!.RamBytes).GreaterThanOrEqualTo(0);
            RuleFor(command => command.Resources!.VideoMemoryBytes).GreaterThanOrEqualTo(0);
            RuleFor(command => command.Resources!.DiskBytes).GreaterThanOrEqualTo(0);
            RuleFor(command => command.Resources!.MinimumComputeTops).Must(v => double.IsFinite(v) && v >= 0);
            RuleFor(command => command.Resources!.MinimumNetworkMbps).Must(v => double.IsFinite(v) && v >= 0);
            RuleFor(command => command.Resources!.SafetyFactor).InclusiveBetween(0.50m, 0.80m);
            RuleFor(command => command.Resources)
                .Must(resources => resources is null || !(resources.RequiresGpu && resources.RequiresNpu))
                .WithMessage("A task cannot require both GPU and NPU simultaneously.");
            RuleFor(command => command.Resources)
                .Must((command, resources) => resources == null ||
                    (!resources.RequiresNpu || resources.VideoMemoryBytes == 0) &&
                    (command.Type != TaskType.Train || !resources.RequiresGpu && !resources.RequiresNpu &&
                        resources.VideoMemoryBytes == 0))
                .WithMessage("ONNX training runs on CPU. NPU inference cannot reserve GPU memory.");
        });

        When(command => command.Partitioning?.Enabled == true, () =>
        {
            RuleFor(command => command.Type)
                .Equal(TaskType.Inference)
                .WithMessage("Model-pipeline partitioning currently supports inference tasks only.");
            RuleFor(command => command.Partitioning!.TargetStageMemoryBytes)
                .GreaterThanOrEqualTo(0)
                .WithMessage("Use zero for automatic placement or a positive memory limit.");
            RuleFor(command => command.Partitioning!.MicroBatchCount)
                .InclusiveBetween(1, limits.MaxMicroBatches);
            RuleFor(command => command.Partitioning!.RequestedStageCount)
                .InclusiveBetween(0, limits.MaxStages);
            RuleFor(command => command.Partitioning!)
                .Must(p => (long)p.RequestedStageCount * p.MicroBatchCount <= limits.MaxStageRuns)
                .WithMessage($"The partition plan exceeds {limits.MaxStageRuns} stage runs.");
        });

        RuleFor(x => x.Inference!.Bindings)
            .Must((command, bindings) => command.Type != TaskType.Inference || bindings is { Count: > 0 })
            .When(command => command.Inference is not null)
            .WithMessage("At least one inference binding must be defined for inference tasks.");

        RuleForEach(x => x.Inference!.Bindings)
            .SetValidator(new InferenceBindingStructureValidator())
            .When(command => command.Inference?.Bindings is { Count: > 0 });

        When(command => !command.FillBindingsViaApi, () =>
        {
            RuleFor(command => command.InitialSubtaskId)
                .NotNull().WithMessage("Initial subtask ID is required when FillBindingsViaApi is false.")
                .Must(id => id is { } value && value != Guid.Empty)
                .WithMessage("Initial subtask ID must be a non-empty GUID when FillBindingsViaApi is false.");
        });

        When(command => command.Inference?.Bindings is { Count: > 0 } && !command.FillBindingsViaApi, () =>
        {
            RuleForEach(command => command.Inference!.Bindings)
                .SetValidator(new InferenceBindingPayloadValidator());
        });
    }

    private static bool ValidAddress(CreateTaskCommand task, string? uri, TaskUploadFileType type, string name) =>
        ArtifactReference.TryParse(uri, out var address) && address.TaskId == task.TaskId &&
        (task.FillBindingsViaApi || address.SubtaskId == task.InitialSubtaskId) &&
        address.FileType == type && address.InputName == name;

    private static bool Unique(IEnumerable<string?> names)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return names.All(n => !string.IsNullOrWhiteSpace(n) && n.Length <= 256 && !n.Any(char.IsControl) && seen.Add(n));
    }

    private sealed class InferenceBindingStructureValidator : AbstractValidator<CreateTaskCommand.InferenceParameters.InferenceBinding>
    {
        public InferenceBindingStructureValidator()
        {
            RuleFor(b => b.TensorName)
                .NotEmpty().WithMessage("Tensor name is required for all inference bindings.")
                .MaximumLength(256).WithMessage("Tensor name cannot exceed 256 characters.");

            RuleFor(b => b.PayloadType)
                .IsInEnum().WithMessage("Payload type is invalid for inference bindings.");
        }
    }

    private sealed class InferenceBindingPayloadValidator : AbstractValidator<CreateTaskCommand.InferenceParameters.InferenceBinding>
    {
        public InferenceBindingPayloadValidator()
        {
            When(b => b.PayloadType == InferencePayloadType.Binary, () =>
            {
                RuleFor(b => b.FileUrl)
                    .NotEmpty().WithMessage("Binary payloads must specify an uploaded file URL.")
                    .MaximumLength(2048).WithMessage("Binary payload file URL cannot exceed 2048 characters.");
            });

            When(b => b.PayloadType != InferencePayloadType.Binary, () =>
            {
                RuleFor(b => b.Payload)
                    .NotEmpty().WithMessage("Non-binary payloads must include inline payload data.");
            });
        }
    }
}
