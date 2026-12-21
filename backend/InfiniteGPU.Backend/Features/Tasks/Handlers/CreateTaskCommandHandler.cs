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
    private readonly AppDbContext _context;
    private readonly ILogger<CreateTaskCommandHandler> _logger;
    private readonly IHubContext<TaskHub, ITaskHubClient> _taskHubContext;
    private readonly TaskAssignmentService _assignmentService;
    private readonly ITaskResourceEstimator _resourceEstimator;

    public CreateTaskCommandHandler(
        AppDbContext context,
        ILogger<CreateTaskCommandHandler> logger,
        IHubContext<TaskHub, ITaskHubClient> taskHubContext,
        TaskAssignmentService assignmentService,
        ITaskResourceEstimator resourceEstimator)
    {
        _context = context;
        _logger = logger;
        _taskHubContext = taskHubContext;
        _assignmentService = assignmentService;
        _resourceEstimator = resourceEstimator;
    }

    public async Task<TaskDto> Handle(CreateTaskCommand request, CancellationToken cancellationToken)
    {
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
        var account = await TaskAccounts.Submission(_context, request.UserId, request.TaskId, cancellationToken)
            ?? throw new UnauthorizedAccessException();
        if (account.ExistingDigest is not null)
            return await ReplayAsync(request, digest, account.ExistingDigest, cancellationToken);
        if (account.Balance <= 0) throw new InsufficientFundsException();

        var now = DateTime.UtcNow;
        var uris = new[] { request.ModelUrl, request.OptimizerModelUrl, request.CheckpointUrl, request.EvalModelUrl }
            .Concat(request.Training?.Inputs.Select(x => x.FileUrl) ?? [])
            .Concat(request.Training?.Outputs.Select(x => x.FileUrl) ?? [])
            .Concat(request.Inference?.Bindings.Select(x => x.FileUrl) ?? []);
        var resources = await _resourceEstimator.EstimateAsync(
            request.UserId, request.Type, uris,
            request.Resources,
            cancellationToken);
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
                var initialSubtask = CreateInitialSubtask(task, request, now, workerIndex, workerCount, batchGroupId);
                initialSubtasks.Add(initialSubtask);
                task.Subtasks.Add(initialSubtask);
            }
        }

        _context.Tasks.Add(task);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // SaveChanges rolled back the aggregate. Only the transaction that won the race dispatches.
            _context.ChangeTracker.Clear();
            var winner = await TaskAccounts.Submission(_context, request.UserId, request.TaskId, cancellationToken);
            return await ReplayAsync(request, digest, winner?.ExistingDigest, cancellationToken);
        }

        if (initialSubtasks.Count > 0)
        {
            foreach (var initialSubtask in initialSubtasks)
                await BroadcastNewSubtaskAsync(initialSubtask, cancellationToken);
            await TaskHub.DispatchPendingSubtaskAsync(_taskHubContext, _assignmentService, cancellationToken);
        }

        return MapTaskDto(task, initialSubtasks.Count == 0);
    }

    private async Task<TaskDto> ReplayAsync(CreateTaskCommand request, string digest, string? stored,
        CancellationToken ct)
    {
        if (!string.Equals(digest, stored, StringComparison.Ordinal))
            throw new SubmissionConflictException();
        return await TaskReadStore.Detail(_context, request.UserId, request.TaskId, ct)
            ?? throw new SubmissionConflictException();
    }

    private Subtask CreateInitialSubtask(TaskEntity task, CreateTaskCommand request, DateTime createdAtUtc,
        int shardIndex, int shardCount, Guid? batchGroupId)
    {
        var serializationOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        // Serialize both inference and training parameters
        // The desktop app will read from the appropriate section based on task type
        var parametersPayload = JsonSerializer.Serialize(new
        {
            inference = request.Inference,
            training = request.Training
        }, serializationOptions);

        var executionSpecRunMode = request.Partitioning?.Enabled == true ? "compile" : task.Type switch
        {
            TaskType.Train => "training",
            _ => "inference"
        };

        var executionSpecPayload = JsonSerializer.Serialize(new
        {
            runMode = executionSpecRunMode,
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
            trainingRound = shardCount > 1
                ? TrainingShardPlanner.FirstRound(request.Training!.Epochs, request.Training.Distributed!.LocalEpochs,
                    request.Training.Distributed.AggregationStrategy, request.Training.BatchSize, request.TaskId)
                : null,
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

    private async Task BroadcastNewSubtaskAsync(Subtask subtask, CancellationToken cancellationToken)
    {
        var dto = TaskHub.CreateAvailabilityDto(subtask);
        var taskDto = subtask.Task is null ? null : TaskHub.BuildTaskDto(subtask.Task);
        var timestampUtc = DateTime.UtcNow;

        var broadcasts = new List<Task>
        {
            _taskHubContext.Clients.Group(TaskHub.ProvidersGroupName)
                .OnAvailableSubtasksChanged(new AvailableSubtasksChangedDto
                {
                    SubtaskId = subtask.Id,
                    TaskId = subtask.TaskId,
                    Status = subtask.Status,
                    TimestampUtc = timestampUtc,
                    Subtask = dto
                })
        };

        if (subtask.Task is not null)
        {
            broadcasts.Add(
                _taskHubContext.Clients.Group(TaskHub.UserGroupName(subtask.Task.UserId))
                    .TaskUpdated(taskDto!));
        }

        await Task.WhenAll(broadcasts);
    }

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
