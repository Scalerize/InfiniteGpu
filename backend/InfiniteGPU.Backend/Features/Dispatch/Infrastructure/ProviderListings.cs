using System.Linq.Expressions;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using Microsoft.EntityFrameworkCore;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

internal static class ProviderListings
{
    // Providers browsing the public queue need resource estimates, never customer inputs, signed links or results.
    private static readonly Expression<Func<Subtask, SubtaskDto>> PublicFields = s => new SubtaskDto
    {
        Id = s.Id, TaskId = s.TaskId, TaskType = s.Task.Type, Status = s.Status,
        ParametersJson = "{}", CreatedAtUtc = s.CreatedAt, RequiresReassignment = s.RequiresReassignment,
        ResourceRequirements = new TaskResourceRequirementsDto
        {
            RamBytes = s.RequiredRamBytes, VideoMemoryBytes = s.RequiredVideoMemoryBytes, DiskBytes = s.RequiredDiskBytes,
            MinimumComputeTops = s.RequiredComputeTops, MinimumNetworkMbps = s.RequiredNetworkMbps,
            RequiresGpu = s.RequiresGpu, RequiresNpu = s.RequiresNpu, SafetyFactor = s.ResourceSafetyFactor
        }
    };

    internal static readonly Func<Subtask, SubtaskDto> Summary = PublicFields.Compile();

    internal static readonly Func<AppDbContext, string, DateTime?, Guid, int, IAsyncEnumerable<SubtaskDto>> Available =
        EF.CompileAsyncQuery((AppDbContext db, string providerId, DateTime? after, Guid cursor, int take) =>
            db.Subtasks.AsNoTracking()
                .Where(s => s.Status == SubtaskStatus.Pending && s.Task.UserId != providerId &&
                    s.Task.Status != TaskState.Completed && s.Task.Status != TaskState.Failed &&
                    s.Task.User.IsActive && s.Task.User.Balance > 0 &&
                    db.Users.Any(u => u.Id == providerId && u.IsActive) &&
                    (after == null || s.CreatedAt > after || s.CreatedAt == after && s.Id.CompareTo(cursor) > 0))
                .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
                .Take(take)
                .Select(PublicFields));

    internal static readonly Func<AppDbContext, string, string, DateTime?, Guid, int, IAsyncEnumerable<SubtaskDto>> DeviceHistory =
        EF.CompileAsyncQuery((AppDbContext db, string providerId, string identifier, DateTime? before, Guid cursor, int take) =>
            // A failed attempt belongs to its original PC even after the plan moves to a new row.
            db.Subtasks.IgnoreQueryFilters().AsNoTracking()
                .Where(s => (s.ReplacedById == null || s.Status == SubtaskStatus.Failed) &&
                    s.Device != null && s.Device.ProviderUserId == providerId &&
                    s.Device.DeviceIdentifier == identifier && s.Device.Provider.IsActive &&
                    s.AssignedProviderId == providerId &&
                    (before == null || s.CreatedAt < before || s.CreatedAt == before && s.Id.CompareTo(cursor) < 0))
                .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id)
                .Take(take)
                .Select(s => new SubtaskDto
                {
                    Id = s.Id, TaskId = s.TaskId, TaskType = s.Task.Type, DeviceId = s.DeviceId,
                    AssignedProviderId = s.AssignedProviderId, Status = s.Status, Progress = s.Progress,
                    ParametersJson = "{}", EstimatedEarnings = s.CostUsd ?? 0, CostUsd = s.CostUsd,
                    DurationSeconds = s.DurationSeconds, CreatedAtUtc = s.CreatedAt,
                    AssignedAtUtc = s.AssignedAt, CompletedAtUtc = s.CompletedAt, StartedAtUtc = s.StartedAt,
                    LastHeartbeatAtUtc = s.LastHeartbeatAtUtc, NextHeartbeatDueAtUtc = s.NextHeartbeatDueAtUtc,
                    FailedAtUtc = s.FailedAtUtc, FailureReason = s.FailureReason
                }));
}
