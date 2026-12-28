using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Subtasks;
using InfiniteGPU.Backend.Shared.Hubs;
using Microsoft.AspNetCore.SignalR;
using Task = System.Threading.Tasks.Task;

namespace InfiniteGPU.Backend.Features.Dispatch.Web;

internal static class DispatchEvents
{
    internal static async Task AssignedAsync(IHubClients<ITaskHubClient> clients, Assignment assignment)
    {
        var job = assignment.Subtask;
        // Never fan out a lease: several PCs belonging to the same provider may be connected at once.
        var payload = new ExecutionRequestedDto
        {
            LeaseId = assignment.LeaseId,
            CompilerCapacities = assignment.CompilerCapacities,
            CompilerTensorBytes = assignment.CompilerTensorBytes,
            GraphBytes = assignment.GraphBytes,
            ActivationLinks = assignment.ActivationLinks,
            GuidanceLink = assignment.GuidanceLink,
            Personal = job.AssignedProviderId == job.Task.UserId,
            ProviderUserId = job.AssignedProviderId!,
            RequestedAtUtc = job.AssignedAt ?? DateTime.UtcNow,
            Subtask = SubtaskMapping.CreateDto(job, allowIterationReuse: assignment.AllowIterationReuse)
        };
        LiveWorkers.TrackRegion(job.Task.UserId, assignment.ConnectionId, payload);
        await clients.Client(assignment.ConnectionId).OnExecutionRequested(payload);
        await Task.WhenAll(
            clients.Group(TaskHub.TaskGroupName(job.TaskId)).OnSubtaskAccepted(TaskHub.CreateAvailabilityDto(job)),
            clients.Group(TaskHub.UserGroupName(job.Task.UserId)).TaskUpdated(TaskHub.BuildTaskDto(job.Task, assignment.Siblings)),
            AvailabilityAsync(clients, job));
    }

    internal static Task ProgressAsync(IHubClients<ITaskHubClient> clients, Subtask job, string providerId)
    {
        var payload = new SubtaskProgressUpdateDto
        {
            Subtask = SubtaskMapping.CreateDto(job, isRequestorView: true),
            ProviderUserId = providerId, Progress = job.Progress, LastHeartbeatAtUtc = job.LastHeartbeatAtUtc!.Value
        };
        return Task.WhenAll(
            clients.Group(TaskHub.TaskGroupName(job.TaskId)).OnProgressUpdate(payload),
            clients.Group(TaskHub.UserGroupName(job.Task.UserId)).OnProgressUpdate(payload),
            clients.Group(TaskHub.ProviderGroupName(providerId)).OnProgressUpdate(payload));
    }

    internal static Task CompletedAsync(IHubClients<ITaskHubClient> clients, Completion result,
        string providerId, object? outputs)
    {
        var job = result.Subtask;
        var task = TaskHub.BuildTaskDto(job.Task, result.Siblings);
        if (job.Pipeline && job.ResultsJson != null)
        {
            using var report = System.Text.Json.JsonDocument.Parse(job.ResultsJson);
            outputs = report.RootElement.GetProperty("outputs").Clone();
        }
        var owner = clients.Group(TaskHub.UserGroupName(job.Task.UserId));
        var subscribers = clients.Group(TaskHub.TaskGroupName(job.TaskId));
        return Task.WhenAll(
            subscribers.OnComplete(new SubtaskCompletionDto
            {
                Subtask = SubtaskMapping.CreateDto(job, isRequestorView: true), ProviderUserId = providerId,
                CompletedAtUtc = job.CompletedAt, Results = outputs
            }),
            result.TaskCompleted ? subscribers.TaskCompleted(task) : Task.CompletedTask,
            result.TaskCompleted ? owner.TaskCompleted(task) : owner.TaskUpdated(task),
            AvailabilityAsync(clients, job));
    }

    internal static async Task GroupCompletedAsync(IHubClients<ITaskHubClient> clients,
        IReadOnlyList<Completion> completed, IReadOnlyDictionary<Guid, object?> outputs)
    {
        var first = completed[0];
        var parent = first.Subtask.Task;
        var task = TaskHub.BuildTaskDto(parent, first.Siblings);
        var subscribers = clients.Group(TaskHub.TaskGroupName(parent.Id));
        await Task.WhenAll(completed.Select(result =>
        {
            var job = result.Subtask;
            return Task.WhenAll(
                subscribers.OnComplete(new SubtaskCompletionDto
                {
                    Subtask = SubtaskMapping.CreateDto(job, isRequestorView: true),
                    ProviderUserId = job.AssignedProviderId!, CompletedAtUtc = job.CompletedAt, Results = outputs[job.Id]
                }),
                AvailabilityAsync(clients, job));
        }));
        var owner = clients.Group(TaskHub.UserGroupName(parent.UserId));
        if (first.TaskCompleted) await Task.WhenAll(subscribers.TaskCompleted(task), owner.TaskCompleted(task));
        else await owner.TaskUpdated(task);
    }

    internal static Task FailedAsync(IHubClients<ITaskHubClient> clients, Failure failure, string providerId)
    {
        var job = failure.Subtask;
        var task = TaskHub.BuildTaskDto(job.Task, failure.Siblings);
        var owner = clients.Group(TaskHub.UserGroupName(job.Task.UserId));
        var subscribers = clients.Group(TaskHub.TaskGroupName(job.TaskId));
        return Task.WhenAll(
            subscribers.OnFailure(new SubtaskFailureDto
            {
                Subtask = SubtaskMapping.CreateDto(job, isRequestorView: true), ProviderUserId = providerId,
                FailedAtUtc = job.FailedAtUtc, WasReassigned = failure.WasReassigned,
                TaskFailed = failure.TaskFailed, Error = new { error = failure.Reason }
            }),
            failure.TaskFailed ? subscribers.TaskFailed(task) : Task.CompletedTask,
            failure.TaskFailed ? owner.TaskFailed(task) : owner.TaskUpdated(task),
            AvailabilityAsync(clients, job));
    }

    internal static Task AvailabilityAsync(IHubClients<ITaskHubClient> clients, Subtask job) =>
        job.Task.Personal ? Task.CompletedTask :
        clients.Group(TaskHub.ProvidersGroupName).OnAvailableSubtasksChanged(new AvailableSubtasksChangedDto
        {
            SubtaskId = job.Id, TaskId = job.TaskId, Status = job.Status,
            TimestampUtc = DateTime.UtcNow, WasReassigned = job.RequiresReassignment,
            Subtask = TaskHub.CreateAvailabilityDto(job)
        });
}
