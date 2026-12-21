using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Training.Domain;
using InfiniteGPU.Backend.Features.Training.Infrastructure;

namespace InfiniteGPU.Backend.Shared.Services;

public interface IDistributedTrainingService
{
    Task<bool> CreateAggregatorIfReadyAsync(Guid completedSubtaskId, CancellationToken cancellationToken);
}

/// <summary>
/// Advances a training barrier before the dispatcher computes the task's final state.
/// New workers cannot be observed until the parent completion, earnings and release commit together.
/// </summary>
public sealed class DistributedTrainingService(AppDbContext context) : IDistributedTrainingService
{
    public async Task<bool> CreateAggregatorIfReadyAsync(Guid completedSubtaskId, CancellationToken cancellationToken)
    {
        if (context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Training completion requires a per-task transaction.");

        var current = await TrainingRoundStore.FindCompletion(context, completedSubtaskId, cancellationToken);
        if (current is null)
            return false;

        var spec = TrainingExecutionSpec.Parse(current);
        var checkpoint = spec.ReadOutput(current.TaskId, current.Id, current.ShardIndex, current.ShardCount,
            current.ResultsJson);
        var groupId = current.BatchGroupId!.Value;
        var store = new TrainingRoundStore(context);
        var strategy = spec.TrainingRound.IsSynchronous ? TrainingShardPlanner.SynchronousSgd : TrainingShardPlanner.LocalSgd;

        if (current.ShardIndex >= 0)
        {
            // A completed worker can be reported twice. A pre-existing aggregator closes this barrier.
            if (await TrainingRoundStore.BarrierNotReady(context, current.TaskId, groupId, cancellationToken))
                return false;

            var workers = await store.ReadWorkersAsync(current, spec.CheckpointUrl, cancellationToken);
            var aggregation = spec.ForAggregation(current.TaskId, current.ShardCount, workers);
            var preferred = workers[0].PreviousAggregatorDevice ?? workers[0].DeviceId;
            store.AddTrainingStep(current, aggregation, groupId, -1, $"{strategy}:{groupId:N}:aggregate", "{}", preferred);
        }
        else
        {
            if (spec.TrainingRound.IsFinal)
                return false;

            var prefix = $"{strategy}:{groupId:N}:next:";
            if (await TrainingRoundStore.HasSuccessor(context, current.TaskId, prefix + "0", cancellationToken))
                return false;

            var next = TrainingShardPlanner.NextRound(spec.TrainingRound, checkpoint.Training);
            var (dataset, devices) = await store.ReadDatasetAsync(current, cancellationToken);

            var nextGroup = Guid.NewGuid();
            var active = TrainingShardPlanner.ActiveWorkers(next, spec.TrainConfig.Distributed!.WorkerCount);
            for (var index = 0; index < active; ++index)
            {
                var worker = spec.ForWorker(next, checkpoint.FileUrl, index, active);
                var preferred = index < devices.Length ? devices[index] : null;
                store.AddTrainingStep(current, worker, nextGroup, index, prefix + index, dataset, preferred);
            }
        }

        // Unique (TaskId, ClientRequestId) keys are the final defense if a caller bypasses the task lock.
        // Leave commit and logging to the dispatcher's existing transaction.
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }
}
