using InfiniteGPU.Backend.Features.Dispatch.Web;
using InfiniteGPU.Backend.Features.Subtasks.Commands;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.SignalR;

namespace InfiniteGPU.Backend.Features.Subtasks.Handlers;

public sealed class AcceptSubtaskCommandHandler(TaskAssignmentService assignments, IHubContext<TaskHub, ITaskHubClient> hub)
{
    public async Task<SubtaskDto?> Handle(AcceptSubtaskCommand request, CancellationToken ct)
    {
        var assignment = await assignments.AcceptSubtaskAsync(
            request.SubtaskId, request.ProviderUserId, request.DeviceId, ct);
        if (assignment is null) return null;
        await DispatchEvents.AssignedAsync(hub.Clients, assignment);
        return TaskHub.CreateAvailabilityDto(assignment.Subtask);
    }
}
