using System.Linq.Expressions;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Subtasks.Queries;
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

    internal sealed record DeviceRow(Guid Id, string? DisplayName, bool IsCurrent, bool Connected,
        bool Busy, DateTime? LastSeenAtUtc, int CompletedLast24Hours, string? Capabilities, bool PersonalOnly);

    internal static readonly Func<AppDbContext, string, string?, Guid?, int, DateTime, DateTime, IAsyncEnumerable<DeviceRow>> Devices =
        EF.CompileAsyncQuery((AppDbContext db, string owner, string? identifier, Guid? after, int take,
            DateTime day, DateTime now) =>
            db.Devices.AsNoTracking()
                .Where(d => d.ProviderUserId == owner && d.Provider.IsActive &&
                    (after == null || d.Id.CompareTo(after.Value) > 0))
                .OrderBy(d => d.Id).Take(take)
                .Select(d => new DeviceRow(d.Id, d.DisplayName, d.DeviceIdentifier == identifier,
                    d.IsConnected && d.LastConnectionId != null,
                    d.Subtasks.Any(s => s.AssignedProviderId == owner &&
                        (s.Status == SubtaskStatus.Assigned || s.Status == SubtaskStatus.Executing)),
                    d.LastSeenAtUtc,
                    d.Subtasks.Count(s => s.AssignedProviderId == owner && s.Status == SubtaskStatus.Completed &&
                        s.CompletedAt >= day && s.CompletedAt <= now),
                    d.HardwareCapabilitiesJson, d.PersonalOnly)));

    // Same ownership and replacement rules as the legacy per-device endpoint, before paging.
    internal static readonly Func<AppDbContext, string, Guid?, bool?, DateTime?, Guid, int, IAsyncEnumerable<ProviderHistoryItem>> History =
        EF.CompileAsyncQuery((AppDbContext db, string owner, Guid? device, bool? personal, DateTime? before, Guid cursor, int take) =>
            db.Subtasks.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.AssignedProviderId == owner && s.Device != null &&
                    s.Device.ProviderUserId == owner && s.Device.Provider.IsActive &&
                    (s.ReplacedById == null || s.Status == SubtaskStatus.Failed) &&
                    (device == null || s.DeviceId == device) &&
                    (personal == null || (s.Task.UserId == owner) == personal) &&
                    (before == null || s.CreatedAt < before || s.CreatedAt == before && s.Id.CompareTo(cursor) < 0))
                .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).Take(take)
                .Select(s => new ProviderHistoryItem(s.Id, s.TaskId, s.Task.Type, s.DeviceId!.Value,
                    s.Task.UserId == owner, s.Status, s.Progress, s.CreatedAt, s.StartedAt,
                    s.CompletedAt, s.FailedAtUtc, s.DurationSeconds, s.CostUsd,
                    new TaskResourceRequirementsDto
                    {
                        RamBytes = s.RequiredRamBytes, VideoMemoryBytes = s.RequiredVideoMemoryBytes, DiskBytes = s.RequiredDiskBytes,
                        MinimumComputeTops = s.RequiredComputeTops, MinimumNetworkMbps = s.RequiredNetworkMbps,
                        RequiresGpu = s.RequiresGpu, RequiresNpu = s.RequiresNpu, SafetyFactor = s.ResourceSafetyFactor
                    })));

    internal static readonly Func<AppDbContext, string, DateTime?, Guid, int, IAsyncEnumerable<SubtaskDto>> Available =
        EF.CompileAsyncQuery((AppDbContext db, string providerId, DateTime? after, Guid cursor, int take) =>
            db.Subtasks.AsNoTracking()
                .Where(s => s.Status == SubtaskStatus.Pending && s.PendingActivationId == null && !s.Task.Personal && s.Task.UserId != providerId &&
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
