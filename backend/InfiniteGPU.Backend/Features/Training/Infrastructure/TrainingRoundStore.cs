using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Training.Domain;
using Microsoft.EntityFrameworkCore;
using TaskStatus = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Training.Infrastructure;

/// <summary>All operations participate in the dispatcher's per-task completion transaction.</summary>
internal sealed class TrainingRoundStore(AppDbContext db)
{
    internal static readonly Func<AppDbContext, Guid, CancellationToken, Task<TrainingCompletion?>> FindCompletion =
        EF.CompileAsyncQuery((AppDbContext context, Guid id, CancellationToken token) =>
            context.Subtasks
                .Where(s => s.Id == id && s.Status == SubtaskStatus.Completed && s.BatchGroupId != null &&
                    s.ShardCount >= 1 && s.Task.Type == TaskType.Train && s.Task.Status != TaskStatus.Failed)
                .Select(s => new TrainingCompletion(s.Id, s.TaskId, s.BatchGroupId, s.ShardIndex, s.ShardCount,
                    s.ExecutionSpecJson, s.ResultsJson, new TrainingResources(
                        s.Task.RequiredRamBytes, s.Task.RequiredDiskBytes, s.Task.RequiredVideoMemoryBytes,
                        s.Task.RequiredComputeTops, s.Task.RequiredNetworkMbps,
                        s.Task.RequiresGpu, s.Task.RequiresNpu, s.Task.ResourceSafetyFactor)))
                .SingleOrDefault());

    internal static readonly Func<AppDbContext, Guid, Guid, CancellationToken, Task<bool>> BarrierNotReady =
        EF.CompileAsyncQuery((AppDbContext context, Guid taskId, Guid groupId, CancellationToken token) =>
            context.Subtasks.Any(s => s.BatchGroupId == groupId && s.TaskId == taskId &&
                (s.ShardIndex < 0 || s.Status != SubtaskStatus.Completed)));

    private static readonly Func<AppDbContext, Guid, Guid, Guid, int, IAsyncEnumerable<TrainingWorkerResult>> CompletedWorkers =
        EF.CompileAsyncQuery((AppDbContext context, Guid taskId, Guid groupId, Guid previous, int take) =>
            context.Subtasks
                .Where(s => s.BatchGroupId == groupId && s.TaskId == taskId &&
                    s.Status == SubtaskStatus.Completed && s.ShardIndex >= 0)
                .OrderBy(s => s.ShardIndex).ThenBy(s => s.Id).Take(take)
                .Select(s => new TrainingWorkerResult(s.Id, s.ShardIndex, s.ResultsJson, s.DeviceId,
                    s.ShardIndex == 0 && previous != Guid.Empty
                        ? context.Subtasks.Where(a => a.Id == previous && a.TaskId == taskId &&
                            a.ShardIndex == -1 && a.Status == SubtaskStatus.Completed)
                            .Select(a => a.DeviceId).FirstOrDefault()
                        : null)));

    internal static readonly Func<AppDbContext, Guid, string, CancellationToken, Task<bool>> HasSuccessor =
        EF.CompileAsyncQuery((AppDbContext context, Guid taskId, string requestId, CancellationToken token) =>
            context.Subtasks.Any(s => s.TaskId == taskId && s.ClientRequestId == requestId));

    private static readonly Func<AppDbContext, Guid, Guid, int, IAsyncEnumerable<TrainingPlacement>> FindDataset =
        EF.CompileAsyncQuery((AppDbContext context, Guid taskId, Guid groupId, int take) =>
            context.Subtasks.Where(s => s.BatchGroupId == groupId && s.TaskId == taskId &&
                    s.ShardIndex >= 0 && s.Status == SubtaskStatus.Completed)
                .OrderBy(s => s.ShardIndex).ThenBy(s => s.Id).Take(take)
                .Select(s => new TrainingPlacement(s.ShardIndex, s.DeviceId, s.ShardIndex == 0 ? s.Params : null)));

    public async Task<(string Dataset, Guid?[] Devices)> ReadDatasetAsync(
        TrainingCompletion current, CancellationToken cancellationToken)
    {
        string? dataset = null;
        var devices = new Guid?[current.ShardCount];
        var index = 0;
        await foreach (var row in FindDataset(db, current.TaskId, current.BatchGroupId!.Value,
            current.ShardCount + 1).WithCancellation(cancellationToken))
        {
            if (index >= devices.Length || index != row.ShardIndex)
                throw new InvalidOperationException("Inconsistent training group.");
            if (index == 0) dataset = row.Dataset;
            devices[index++] = row.DeviceId;
        }
        if (index != devices.Length || string.IsNullOrWhiteSpace(dataset))
            throw new InvalidOperationException("The original training dataset is missing.");
        return (dataset, devices);
    }

    public async Task<IReadOnlyList<TrainingWorkerResult>> ReadWorkersAsync(
        TrainingCompletion current, string checkpointUrl, CancellationToken cancellationToken)
    {
        // Read one extra row to fail closed on a duplicate in an existing database.
        var workers = new List<TrainingWorkerResult>(current.ShardCount);
        var previous = ArtifactReference.TryParse(checkpointUrl, out var address) && address.TaskId == current.TaskId &&
            address.FileType == TaskUploadFileType.CheckpointShard && address.InputName == "aggregate"
            ? address.SubtaskId : Guid.Empty;
        await foreach (var row in CompletedWorkers(db, current.TaskId, current.BatchGroupId!.Value, previous,
            current.ShardCount + 1).WithCancellation(cancellationToken))
            workers.Add(row);
        return workers;
    }

    public void AddTrainingStep(TrainingCompletion current, TrainingExecutionSpec spec,
        Guid groupId, int index, string requestId, string parameters, Guid? preferredDevice)
    {
        var resources = current.Resources;
        var isAggregate = index < 0;
        var diskBytes = resources.DiskBytes;
        var ramBytes = resources.RamBytes;
        if (isAggregate)
        {
            // The aggregator reads one checkpoint at a time. It stages the files on disk.
            var reports = spec.TrainingRound.Workers;
            var largest = reports.Max(static worker => worker.CheckpointBytes);
            var staged = reports.Sum(static worker => worker.CheckpointBytes);
            diskBytes = Math.Max(diskBytes, checked(staged + 2 * largest));
            ramBytes = Math.Max(ramBytes, checked(4 * largest));
        }

        db.Subtasks.Add(new Subtask
        {
            TaskId = current.TaskId,
            BatchGroupId = groupId,
            ShardIndex = index,
            ShardCount = spec.Shard?.Count ?? current.ShardCount,
            PreferredDeviceId = preferredDevice,
            ClientRequestId = requestId,
            Params = parameters,
            ExecutionSpecJson = spec.Serialize(),
            OnnxModelBlobUri = spec.OnnxModelUrl,
            RequiredRamBytes = ramBytes,
            RequiredDiskBytes = diskBytes,
            RequiredVideoMemoryBytes = isAggregate ? 0 : resources.VideoMemoryBytes,
            RequiredComputeTops = isAggregate ? 0 : resources.ComputeTops,
            RequiredNetworkMbps = resources.NetworkMbps,
            RequiresGpu = !isAggregate && resources.RequiresGpu,
            RequiresNpu = !isAggregate && resources.RequiresNpu,
            ResourceSafetyFactor = resources.SafetyFactor
        });
    }
}
