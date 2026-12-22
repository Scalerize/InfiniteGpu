using InfiniteGPU.Backend.Features.Tasks.Models;
using InfiniteGPU.Contracts.Models;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Tasks.Application;

internal readonly record struct HistoryPage(int Skip, int Take)
{
    internal static HistoryPage? Parse(int? skip, int? take) =>
        skip is < 0 || take is < 1 or > 200 ? null : new HistoryPage(skip ?? 0, take ?? 100);
}

internal sealed record RequestHistory(string Owner, TaskState? Status, HistoryPage Page);
internal sealed record RequestTotalsDto(long Active, long Requested24h, long Completed24h, decimal ChargedUsd);
internal sealed record WorkHistory(string Owner, Guid TaskId, HistoryPage Page);
internal sealed record WorkDetails(string Owner, Guid TaskId, Guid WorkId, HistoryPage Timeline);

internal interface ITaskHistory
{
    Task<RequestTotalsDto?> TotalsAsync(string owner, CancellationToken ct);
    Task<TaskDto[]> ListAsync(RequestHistory request, CancellationToken ct);
    Task<TaskDto?> FindAsync(string owner, Guid id, CancellationToken ct);
    Task<SubtaskDto[]> ListWorkAsync(WorkHistory request, CancellationToken ct);
    Task<SubtaskDto?> FindWorkAsync(WorkDetails request, CancellationToken ct);
    Task<RequestorIntakeDto> IntakeAsync(CancellationToken ct);
}
