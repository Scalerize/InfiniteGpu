using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Delegation.Infrastructure;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using Microsoft.EntityFrameworkCore;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private static readonly Func<AppDbContext, DateTime, int, IAsyncEnumerable<Guid>> ExpiringRegions =
        EF.CompileAsyncQuery((AppDbContext context, DateTime now, int take) =>
            context.RegionSessions.TagWith("Regions.Expired").Where(s => s.ExpiresAtUtc <= now)
                .OrderBy(s => s.ExpiresAtUtc).ThenBy(s => s.Id).Take(take)
                .Select(s => s.Id));

    private static readonly Func<AppDbContext, Guid[], IAsyncEnumerable<Guid>> PendingRegions =
        EF.CompileAsyncQuery((AppDbContext context, Guid[] ids) =>
            from session in context.RegionSessions.TagWith("Regions.Pending")
            join task in context.Tasks on session.LastTaskId equals task.Id
            where ids.Contains(session.Id) && task.UserId == session.UserId &&
                task.Status != TaskState.Completed && task.Status != TaskState.Failed
            select task.Id);

    internal Task<string?> CloseRegionAsync(string owner, RunTarget target, Guid id, CancellationToken ct) =>
        AtomicAsync(async token =>
        {
            var now = Now;
            // Acquire the session row before reading LastTaskId. An in-flight submit must either
            // commit before this cancellation or observe ClosedAtUtc and roll back its task.
            await db.RegionSessions.Where(s => s.Id == id && s.UserId == owner && s.Target == target && s.ClosedAtUtc == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.ClosedAtUtc, now)
                    .SetProperty(s => s.ReservedUsd, 0m), token);
            var session = await RegionStore.Find(db, owner, target, id, token);
            if (session == null) return null;
            if (session.LastTaskId is Guid taskId)
                await StopTasksAsync([taskId], owner, "Region session closed", now, token);
            return "closed";
        }, ct, retryConflict: true);

    internal async Task<int> ExpireRegionsAsync(CancellationToken ct)
    {
        var now = Now;
        LiveWorkers.ForgetExpiredRegions(new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)));
        var ids = await ExpiringRegions(db, now, _limits.BatchSize).ToArrayAsync(ct);
        if (ids.Length == 0) return 0;
        var expired = await AtomicAsync(async token =>
        {
            await db.RegionSessions.Where(s => ids.Contains(s.Id) && s.ExpiresAtUtc <= now)
                .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.ClosedAtUtc, now)
                    .SetProperty(s => s.ReservedUsd, 0m), token);
            var active = await PendingRegions(db, ids).ToArrayAsync(token);
            if (active.Length > 0) await StopTasksAsync(active, null, "Region session expired", now, token);
            // Keep the existing task and receipt history. The short-lived quote no longer admits calls.
            await db.RegionSessions.Where(s => ids.Contains(s.Id) && s.ExpiresAtUtc <= now).ExecuteDeleteAsync(token);
            return ids;
        }, ct, retryConflict: true);
        return expired?.Length ?? 0;
    }
}
