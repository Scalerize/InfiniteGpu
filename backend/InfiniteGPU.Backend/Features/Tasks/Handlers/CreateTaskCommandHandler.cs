using InfiniteGPU.Backend.Features.Dispatch.Web;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using Microsoft.Extensions.Options;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using System.Threading.Tasks;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Backend.Shared.Services;
using TaskEntity = InfiniteGPU.Backend.Data.Entities.Task;
using TaskStatusEnum = InfiniteGPU.Contracts.Models.TaskStatus;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Features.Subtasks;
using Task = System.Threading.Tasks.Task;

namespace InfiniteGPU.Backend.Features.Tasks.Handlers;

internal sealed class SubmissionConflictException() : Exception("Task or subtask ID already in use.");
internal sealed class InsufficientFundsException() : Exception("Insufficient balance. Please add funds to your account before creating tasks.");

public class CreateTaskCommandHandler
{
    private readonly RateCard _rates;
    private readonly RunContext? _scope;
    private readonly ITrainingPrices? _trainingPrices;
    private readonly AppDbContext _context;
    private readonly ILogger<CreateTaskCommandHandler> _logger;
    private readonly IHubContext<TaskHub, ITaskHubClient> _taskHubContext;
    private readonly TaskAssignmentService _assignmentService;
    private readonly ITaskResourceEstimator _resourceEstimator;
    private readonly DispatchOptions _dispatch;
    private readonly InferenceOptions _inference;

    public CreateTaskCommandHandler(
        AppDbContext context,
        ILogger<CreateTaskCommandHandler> logger,
        IHubContext<TaskHub, ITaskHubClient> taskHubContext,
        TaskAssignmentService assignmentService,
        ITaskResourceEstimator resourceEstimator, IOptions<RateCard>? pricing = null, RunContext? scope = null,
        ITrainingPrices? trainingPrices = null, IOptions<DispatchOptions>? dispatch = null,
        IOptions<InferenceOptions>? inference = null)
    {
        _context = context;
        _rates = pricing?.Value ?? new RateCard();
        _scope = scope;
        _trainingPrices = trainingPrices;
        _dispatch = dispatch?.Value ?? new();
        _inference = inference?.Value ?? new();
        _logger = logger;
        _taskHubContext = taskHubContext;
        _assignmentService = assignmentService;
        _resourceEstimator = resourceEstimator;
    }

    public async Task<TaskDto> Handle(CreateTaskCommand request, CancellationToken cancellationToken)
    {
        // A refresh of a price with the same accepted ceiling must not change replay identity.
        var fingerprint = request.Training is { QuoteId: not null } train
            ? request with { Training = train with { QuoteId = null } } : request;
        var body = JsonSerializer.SerializeToUtf8Bytes(fingerprint);
        var digest = Convert.ToHexString(SHA256.HashData(body));
        var pricedBody = request.Training?.MaxCostUsd == null ? null : body;
        var account = await TaskAccounts.Submission(_context, request.UserId, request.TaskId, cancellationToken)
            ?? throw new UnauthorizedAccessException();
        if (account.ExistingDigest is not null)
            return await ReplayAsync(request, digest, account.ExistingDigest, pricedBody, cancellationToken);
        if (request.FillBindingsViaApi && _scope?.Target is RunTarget.Personal or RunTarget.Mixed)
            throw new ArgumentException("Use request templates to save this destination.");
        if (_scope?.Personal != true && account.Balance <= 0) throw new InsufficientFundsException();

        var now = DateTime.UtcNow;
        var capture = request.Training?.CapturedSgd;
        var uris = new[] { request.ModelUrl, request.OptimizerModelUrl, request.CheckpointUrl, request.EvalModelUrl,
                capture?.ProgramUrl, capture?.ManifestUrl }
            .Concat(request.Training?.Inputs.Select(x => x.FileUrl) ?? [])
            .Concat(request.Training?.Outputs.Select(x => x.FileUrl) ?? [])
            .Concat(request.Inference?.Bindings.Select(x => x.FileUrl) ?? []);
        var resources = await _resourceEstimator.EstimateAsync(
            request.UserId, request.Type, uris,
            request.Resources,
            cancellationToken);
        var kernelProfile = request.Type == TaskType.Inference ? resources.InferenceProfile(_scope?.DefaultGraphProfile) : null;
        if (request.Type == TaskType.Inference && !resources.CanPlaceInference(kernelProfile))
            throw new ArgumentException("Unsupported graph runtime requirements.");
        if (capture?.Weights is { } weights && weights.GraphBytes != resources.TrainingProgramBytes)
            throw new ArgumentException("The captured training graph has a different size from its pinned declaration.");
        var inferenceBindings = MapInferenceBindings(request.Inference, request.FillBindingsViaApi);
        var outputBindings = MapOutputBindings(request.Inference);
        var task = new TaskEntity
        {
            Id = request.TaskId,
            Name = request.Name,
            SubmissionSha256 = digest,
            UserId = request.UserId,
            Type = request.Type,
            OnnxModelBlobUri = request.ModelUrl,
            OptimizerModelBlobUri = request.OptimizerModelUrl,
            CheckpointBlobUri = request.CheckpointUrl,
            EvalModelBlobUri = request.EvalModelUrl,
            Status = TaskStatusEnum.Pending,
            CreatedAt = now,
            FillBindingsViaApi = request.FillBindingsViaApi,
            RequiredRamBytes = resources.RamBytes,
            RequiredVideoMemoryBytes = resources.VideoMemoryBytes,
            RequiredDiskBytes = resources.DiskBytes,
            RequiredComputeTops = resources.MinimumComputeTops,
            RequiredNetworkMbps = resources.MinimumNetworkMbps,
            RequiresGpu = resources.RequiresGpu,
            RequiresNpu = resources.RequiresNpu,
            ResourceSafetyFactor = resources.SafetyFactor,
            InferenceBindings = inferenceBindings,
            OutputBindings = outputBindings,
            Subtasks = new List<Subtask>()
        };

        var initialSubtasks = new List<Subtask>();

        if (!request.FillBindingsViaApi)
        {
            var workerCount = request.Type == TaskType.Train && request.Training?.Distributed?.Enabled == true
                ? request.Training.Distributed.WorkerCount
                : 1;
            var batchGroupId = workerCount > 1 ? Guid.NewGuid() : (Guid?)null;
            for (var workerIndex = 0; workerIndex < workerCount; workerIndex++)
            {
                var initialSubtask = CreateInitialSubtask(task, request, now, workerIndex, workerCount, batchGroupId, kernelProfile);
                initialSubtasks.Add(initialSubtask);
                task.Subtasks.Add(initialSubtask);
            }
        }

        try
        {
            if (task.FillBindingsViaApi)
            {
                var keys = await TemplateStore.CurrentKeys(_context, task.UserId, now).ToArrayAsync(cancellationToken);
                _context.RequestTemplates.Add(TemplateStore.ConvertLegacy(task, keys.Length == 1 ? keys[0] : null,
                    resources.OnnxPackage, request.Partitioning, kernelProfile));
                _context.Tasks.Add(task);
                await _context.SaveChangesAsync(cancellationToken);
            }
            else
            {
                var ram = resources.WorkloadRamBytes > 0 ? resources.WorkloadRamBytes : 1L << 30;
                // Price the entire workload as for pinned inference. Only executors
                // reserve their own assigned ranges, never the entire immutable base.
                if (capture?.Weights is { } pinned) ram = checked(ram + 2 * pinned.WeightBytes);
                var price = Price(request, ram, task.RequiresGpu, task.RequiresNpu);
                bool autoBatches = OnnxCompilerAdmission.CanChooseBatches(request);
                if (task.Type == TaskType.Inference && await OnnxCompilerAdmission.SelectAsync(_context, task,
                        _scope, price, request.Partitioning, resources.InputBytes, 1, _dispatch, _inference,
                        cancellationToken, resources.OnnxPackage, autoBatches, kernelProfile) is { } compiler)
                {
                    var work = initialSubtasks.Single();
                    work.ExecutionSpecJson = compiler.Spec;
                    work.RequiredRamBytes = compiler.RamBytes;
                    work.RequiredComputeTops = 0;
                    work.RequiredVideoMemoryBytes = 0;
                    work.RequiresGpu = work.RequiresNpu = false;
                }
                else if (OnnxCompilerAdmission.DeferredSpec(task, request.Partitioning, resources.InputBytes, 1, _inference,
                    autoBatches, kernelProfile) is { } pending)
                {
                    initialSubtasks.Single().ExecutionSpecJson = pending;
                }
                await RunAdmission.SaveAsync(_context, task, price, _scope, cancellationToken);
            }
        }
        catch (AdmissionException e) when (e.Status == 402 && _scope?.KeyId == null && _scope?.Ceiling == null)
        {
            throw new InsufficientFundsException();
        }
        catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // SaveChanges rolled back the aggregate. Only the transaction that won the race dispatches.
            _context.ChangeTracker.Clear();
            var winner = await TaskAccounts.Submission(_context, request.UserId, request.TaskId, cancellationToken);
            return await ReplayAsync(request, digest, winner?.ExistingDigest, pricedBody, cancellationToken);
        }

        if (initialSubtasks.Count > 0)
        {
            foreach (var initialSubtask in initialSubtasks)
                await BroadcastNewSubtaskAsync(initialSubtask);
            await TaskHub.DispatchPendingSubtaskAsync(_taskHubContext, _assignmentService, cancellationToken);
        }

        return MapTaskDto(task, initialSubtasks.Count == 0);
    }

    private FrozenPrice Price(CreateTaskCommand request, long ram, bool gpu, bool npu)
    {
        if (request.Type != TaskType.Train)
            return _rates.Compute(1, ram, gpu ? ram : 0, gpu, npu);
        var training = request.Training ?? throw new ArgumentException("Training settings are required.");
        if (training.MaxTrainingSteps == null && training.MaxCostUsd == null && training.QuoteId == null && training.SampleCount == null)
            return _rates.Compute(training.Epochs, ram, gpu ? ram : 0, gpu, npu, training: true);

        if (gpu || npu || training.MaxTrainingSteps is not { } steps || training.SampleCount is <= 0 ||
            training.BatchSize > 0 && training.SampleCount == null ||
            training.Distributed is { Enabled: true } distributed && training.SampleCount < distributed.WorkerCount)
            throw new ArgumentException("Check the CPU training limit and the number of examples.");
        // Reference steps are computed over the whole dataset. Splitting a partial batch
        // amongst more workers must never turn it into additional billable updates.
        var reference = TrainingShardPlanner.ComputeSteps(training.SampleCount ?? 1, training.Epochs,
            training.BatchSize, training.GradientAccumulationSteps);
        if (reference.OptimizerSteps != steps)
            throw new ArgumentException("Review the training price after changing examples, epochs or batch size.");
        return (_trainingPrices ?? throw new AdmissionException(503, "Training prices unavailable."))
            .Accept(request.UserId, request.TaskId, "onnx", steps, ram, training.QuoteId, training.MaxCostUsd);
    }

    private static TrainingRoundDto? FirstRound(CreateTaskCommand request, int workers)
    {
        if (request.Type != TaskType.Train || request.Training is not { } training) return null;
        if (workers > 1)
            return TrainingShardPlanner.FirstRound(training.Epochs, training.Distributed!.LocalEpochs,
                training.Distributed.AggregationStrategy, training.BatchSize, request.TaskId)
                with { ExpectedSamples = training.SampleCount };
        if (training.MaxTrainingSteps == null) return null;
        return TrainingShardPlanner.FirstRound(training.Epochs, training.Epochs)
            with { TaskId = request.TaskId, ExpectedSamples = training.SampleCount };
    }

    private async Task<TaskDto> ReplayAsync(CreateTaskCommand request, string digest, string? stored,
        byte[]? pricedBody, CancellationToken ct)
    {
        if (!string.Equals(digest, stored, StringComparison.Ordinal) &&
            (pricedBody == null || !MaximumCostIdentity.MatchesOtherScale(stored, pricedBody, "MaxCostUsd"u8, "Training"u8)))
            throw new SubmissionConflictException();
        var existing = await TaskReadStore.Detail(_context, request.UserId, request.TaskId, _scope?.KeyId, true, ct);
        if (existing == null || existing.Personal != (_scope?.Personal == true) || existing.Mixed != (_scope?.Mixed == true))
            throw new SubmissionConflictException();
        return existing;
    }

    private Subtask CreateInitialSubtask(TaskEntity task, CreateTaskCommand request, DateTime createdAtUtc,
        int shardIndex, int shardCount, Guid? batchGroupId, KernelProfileDto? kernelProfile)
    {
        if (request.Training?.CapturedSgd != null)
            return CapturedProgramPlan.Start(task, request, createdAtUtc, _inference);

        var serializationOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        // Serialize both inference and training parameters
        // The desktop app will read from the appropriate section based on task type
        var parametersPayload = JsonSerializer.Serialize(new
        {
            inference = request.Inference,
            training = request.Training is { } settings
                ? settings with { QuoteId = null, MaxCostUsd = null, MaxTrainingSteps = null, SampleCount = null } : null
        }, serializationOptions);

        var executionSpecRunMode = request.Partitioning?.Enabled == true ? "compile" : task.Type switch
        {
            TaskType.Train => "training",
            _ => "inference"
        };

        var executionSpecPayload = JsonSerializer.Serialize(new
        {
            runMode = executionSpecRunMode,
            kernelProfile,
            trainingProtocol = task.Type == TaskType.Train ? HardwareCapabilitiesDto.CaptureProtocol : (int?)null,
            onnxModelUrl = task.OnnxModelBlobUri,
            optimizerModelUrl = task.OptimizerModelBlobUri,
            checkpointUrl = task.CheckpointBlobUri,
            evalModelUrl = task.EvalModelBlobUri,
            trainConfig = task.Type == TaskType.Train && request.Training is not null
                ? new
                {
                    request.Training.Epochs,
                    request.Training.BatchSize,
                    request.Training.LearningRate,
                    request.Training.GradientAccumulationSteps,
                    request.Training.Distributed
                }
                : null,
            shard = shardCount > 1 ? new { index = shardIndex, count = shardCount, fraction = 1m / shardCount } : null,
            trainingRound = FirstRound(request, shardCount),
            partitioning = request.Partitioning,
            taskType = task.Type
        }, serializationOptions);

        return new Subtask
        {
            Id = shardIndex == 0 ? request.InitialSubtaskId ?? Guid.NewGuid() : Guid.NewGuid(),
            Task = task,
            TaskId = task.Id,
            BatchGroupId = batchGroupId,
            ShardIndex = shardIndex,
            ShardCount = shardCount,
            Params = parametersPayload,
            ExecutionSpecJson = executionSpecPayload,
            OnnxModelBlobUri = task.OnnxModelBlobUri,
            RequiredRamBytes = task.RequiredRamBytes,
            RequiredVideoMemoryBytes = request.Partitioning?.Enabled == true ? 0 : task.RequiredVideoMemoryBytes,
            RequiredDiskBytes = task.RequiredDiskBytes,
            RequiredComputeTops = task.RequiredComputeTops,
            RequiredNetworkMbps = task.RequiredNetworkMbps,
            RequiresGpu = request.Partitioning?.Enabled == true ? false : task.RequiresGpu,
            RequiresNpu = request.Partitioning?.Enabled != true && task.RequiresNpu,
            ResourceSafetyFactor = task.ResourceSafetyFactor,
            CreatedAt = createdAtUtc
        };
    }

    private Task BroadcastNewSubtaskAsync(Subtask subtask) =>
        Task.WhenAll(DispatchEvents.AvailabilityAsync(_taskHubContext.Clients, subtask),
            _taskHubContext.Clients.Group(TaskHub.UserGroupName(subtask.Task.UserId))
                .TaskUpdated(TaskHub.BuildTaskDto(subtask.Task)));

    private static TaskDto MapTaskDto(TaskEntity task,
        bool stripPayloads)
    {
        return new TaskDto
        {
            Id = task.Id,
            Name = task.Name,
            Type = task.Type,
            ModelUrl = task.OnnxModelBlobUri ?? "",
            OptimizerModelUrl = task.OptimizerModelBlobUri,
            CheckpointUrl = task.CheckpointBlobUri,
            EvalModelUrl = task.EvalModelBlobUri,
            Status = task.Status,
            EstimatedCost = task.EstimatedCost,
            Personal = task.Personal, Mixed = task.Mixed,
            FillBindingsViaApi = task.FillBindingsViaApi,
            Inference = task.InferenceBindings?.Any() == true || task.OutputBindings?.Any() == true
                ? new TaskDto.InferenceParametersDto
                {
                    Bindings = task.InferenceBindings
                        ?.Select(binding => new TaskDto.InferenceParametersDto.BindingDto
                        {
                            TensorName = binding.TensorName,
                            PayloadType = binding.PayloadType,
                            Payload = stripPayloads ? null : binding.Payload,
                            FileUrl = stripPayloads ? null : binding.FileUrl
                        })
                        .ToList() ?? new List<TaskDto.InferenceParametersDto.BindingDto>(),
                    Outputs = task.OutputBindings
                        ?.Select(output => new TaskDto.InferenceParametersDto.OutputBindingDto
                        {
                            TensorName = output.TensorName,
                            PayloadType = output.PayloadType,
                            FileFormat = output.FileFormat
                        })
                        .ToList() ?? new List<TaskDto.InferenceParametersDto.OutputBindingDto>()
                }
                : null,
            CreatedAt = task.CreatedAt,
            SubtasksCount = task.Subtasks?.Count ?? 0
        };
    }

    private static IList<TaskInferenceBinding> MapInferenceBindings(
        CreateTaskCommand.InferenceParameters? inference,
        bool stripPayloads)
    {
        if (inference?.Bindings is null || inference.Bindings.Count == 0)
        {
            return new List<TaskInferenceBinding>();
        }

        return inference.Bindings
            .Select(binding => new TaskInferenceBinding
            {
                TensorName = binding.TensorName,
                PayloadType = binding.PayloadType,
                Payload = stripPayloads ? null : binding.Payload,
                FileUrl = stripPayloads ? null : binding.FileUrl
            })
            .ToList();
    }

    private static IList<TaskOutputBinding> MapOutputBindings(
        CreateTaskCommand.InferenceParameters? inference)
    {
        if (inference?.Outputs is null || inference.Outputs.Count == 0)
        {
            return new List<TaskOutputBinding>();
        }

        return inference.Outputs
            .Select(output => new TaskOutputBinding
            {
                TensorName = output.TensorName,
                PayloadType = output.PayloadType,
                FileFormat = output.FileFormat
            })
            .ToList();
    }
}
