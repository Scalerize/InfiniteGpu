using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Dispatch.Web;
using InfiniteGPU.Backend.Features.Subtasks.Commands;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Subtasks.Handlers;

public sealed class CompleteSubtaskCommandHandler(
    TaskAssignmentService assignments, IHubContext<TaskHub, ITaskHubClient> hub, IOptions<DispatchOptions> options)
{
    public async Task<SubtaskDto?> Handle(CompleteSubtaskCommand request, Guid deviceId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ResultsJson) ||
            Encoding.UTF8.GetByteCount(request.ResultsJson) > options.Value.MaxResultBytes) return null;
        SubmitResultDto? submission;
        try { submission = JsonSerializer.Deserialize<SubmitResultDto>(request.ResultsJson, JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
        if (submission?.LeaseId is not { } leaseId || deviceId == Guid.Empty) return null;

        var lease = new WorkerLease(request.SubtaskId, leaseId, deviceId, request.ProviderUserId);
        var completion = await assignments.CompleteSubtaskAsync(lease, submission, ct);
        if (completion is null) return null;
        if (!completion.Replay)
            await DispatchEvents.CompletedAsync(hub.Clients, completion, lease.ProviderId, submission.Outputs);
        return SubtaskMapping.CreateDto(completion.Subtask);
    }
}
