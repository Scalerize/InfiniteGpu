using System.Linq.Expressions;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Tasks.Infrastructure;

internal static class PublishedCheckpoints
{
    // Apply after scoping by task, owner, completion and, for public calls, API key.
    // Inference and native language adapters retain their own result selection.
    internal static readonly Expression<Func<Subtask, bool>> FinalOrOther = s =>
        s.Task.Type != TaskType.Train || s.Cooperative ||
        !s.Pipeline && !s.Task.Items.Any() &&
        (
            // A standalone worker owns the entire checkpoint. In a distributed
            // round only the reducer owns it, including a one-worker tail.
            !s.Task.ExecutionPlans.Any() && s.Id == s.Task.Subtasks
                .Where(t => t.Status == SubtaskStatus.Completed && t.ReplacedById == null &&
                    (t.ShardIndex == -1 || t.BatchGroupId == null && t.ShardIndex == 0 && t.ShardCount == 1))
                .OrderByDescending(t => t.CompletedAt).ThenByDescending(t => t.Id)
                .Select(t => t.Id).FirstOrDefault() ||
            // Captured SGD updates on the last microbatch of the terminal
            // stage. The remaining ranks contain private gradient contributions.
            s.ExecutionStage!.IsTerminal && s.ShardIndex == s.ShardCount - 1 &&
            s.BatchGroupId == s.ExecutionStage.ExecutionPlanId &&
            s.ExecutionStage.ExecutionPlan.Status == ExecutionPlanStatus.Completed &&
            s.ShardCount == s.ExecutionStage.ExecutionPlan.MicroBatchCount &&
            s.BatchGroupId == s.Task.ExecutionPlans.OrderByDescending(p => p.CompletedAtUtc)
                .ThenByDescending(p => p.CreatedAtUtc).ThenByDescending(p => p.Id)
                .Select(p => p.Id).FirstOrDefault()
        );
}
