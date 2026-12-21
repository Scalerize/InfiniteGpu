using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using Microsoft.EntityFrameworkCore;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    internal async Task<Failure?> FailAsync(WorkerLease lease, string reason, CancellationToken ct,
        Func<Guid, bool>? stopAfterOutput = null, bool settlementRefused = false)
    {
        var work = await GetLeaseAsync(lease, ct);
        if (work is null || !work.Active(Now)) return null;

        var now = Now;
        await LockParentsAsync([work.TaskId], now, ct);
        await ReleaseAsync(lease, Now, ct);
        var retry = !settlementRefused && work.Attempts < _limits.MaxAttempts;
        var terminalReason = settlementRefused ? reason : "A required worker exhausted its retry budget";
        if (work.Cooperative)
        {
            var group = await DispatchQueries.CollectAsync(
                DispatchQueries.GroupJobs(db, [work.TaskId], now, work.ShardCount + 1), ct);
            Expect(group.Count, work.ShardCount);
            retry &= group.All(x => x.Attempts < _limits.MaxAttempts);
            await RevokeGroupLeasesAsync([work.TaskId], now, ct);
            if (stopAfterOutput?.Invoke(work.TaskId) == true)
            {
                retry = false;
                terminalReason = reason = "The worker stopped after delivering partial output";
            }
            await FailRowsAsync(group.Select(x => x.SubtaskId).ToArray(), retry, reason, now, null, ct);
        }
        else
            await FailRowsAsync([lease.SubtaskId], retry, reason, now, work.Version, ct);

        if (!retry && (!work.Api || work.Cooperative))
            await StopTasksAsync([work.TaskId], null, terminalReason, now, ct);

        var row = await LoadAsync(lease.SubtaskId, ct);
        return new Failure(row.Attach(), row.Siblings, retry, row.Parent.Status == TaskState.Failed, reason);
    }

    internal async Task<List<Expiry>> FindExpiredAsync(CancellationToken ct)
    {
        var candidates = await DispatchQueries.CollectAsync(DispatchQueries.Expired(db, Now, _limits.BatchSize), ct);
        if (!candidates.Any(x => x.CooperativeSize > 0)) return candidates;
        // One expired rank revokes the whole barrier. Bound the total number of rows before expansion.
        var seeds = new List<Expiry>();
        var seen = new HashSet<Guid>();
        int cost = 0;
        foreach (var item in candidates)
        {
            if (item.CooperativeSize > 0 && !seen.Add(item.TaskId)) continue;
            var increment = Math.Max(1, item.CooperativeSize);
            if (cost > 0 && cost + increment > _limits.BatchSize) continue;
            cost += increment;
            seeds.Add(item);
        }
        return seeds;
    }

    private Task<int> RevokeGroupLeasesAsync(Guid[] tasks, DateTime now, CancellationToken ct) =>
        db.ExecutionLeases.Where(l => tasks.Contains(l.Subtask.TaskId) && l.Subtask.Cooperative &&
                l.ReleasedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ReleasedAtUtc, now), ct);

    internal async Task<IReadOnlyList<Failure>?> RecoverAsync(IReadOnlyList<Expiry> expired, CancellationToken ct,
        Func<Guid, bool>? stopAfterOutput = null)
    {
        var now = Now;
        var activeParents = expired.Where(x => !x.Terminal).Select(x => x.TaskId).Distinct().ToArray();
        if (activeParents.Length != 0) await LockParentsAsync(activeParents, now, ct);

        var singles = expired.Where(x => x.CooperativeSize == 0).ToList();
        if (singles.Count != 0)
        {
            var singleIds = singles.Select(x => x.SubtaskId).ToArray();
            await db.ExecutionLeases.Where(l => singleIds.Contains(l.SubtaskId) && l.ReleasedAtUtc == null &&
                    l.ExpiresAtUtc <= now)
                .ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ReleasedAtUtc, now), ct);
        }

        var groups = expired.Where(x => x.CooperativeSize > 0).ToDictionary(x => x.TaskId);
        if (groups.Count != 0)
        {
            var tasks = groups.Keys.ToArray();
            var size = groups.Values.Sum(s => s.CooperativeSize);
            var members = await DispatchQueries.CollectAsync(DispatchQueries.GroupJobs(db, tasks, now, size + 1), ct);
            Expect(members.Count, size);
            foreach (var group in members.GroupBy(x => x.TaskId))
            {
                var seed = groups[group.Key];
                Expect(group.Count(), seed.CooperativeSize);
                // A competing sweep might already have reassigned this exact task to a fresh cohort.
                if (!group.Any(m => m.SubtaskId == seed.SubtaskId && m.Expired)) return null;
                var attempts = group.Max(m => m.Attempts);
                singles.AddRange(group.Select(m => seed with { SubtaskId = m.SubtaskId, Attempts = attempts }));
            }
            await RevokeGroupLeasesAsync(tasks, now, ct);
        }

        var ids = singles.Select(x => x.SubtaskId).ToArray();
        var stopped = singles.Where(x => !x.Terminal && (!x.Api || x.CooperativeSize > 0) && x.Attempts >= _limits.MaxAttempts)
            .Select(x => x.TaskId).ToHashSet();
        if (stopAfterOutput != null)
            foreach (var group in groups.Values)
                if (!group.Terminal && stopAfterOutput(group.TaskId)) stopped.Add(group.TaskId);
        var retry = singles.Where(x => !x.Terminal && !stopped.Contains(x.TaskId) &&
            x.Attempts < _limits.MaxAttempts).Select(x => x.SubtaskId).ToHashSet();

        const string reason = "The worker stopped reporting progress";
        await FailRowsAsync(retry.ToArray(), true, reason, now, null, ct);
        await FailRowsAsync(ids.Where(x => !retry.Contains(x)).ToArray(), false, reason, now, null, ct);
        if (stopped.Count > 0) await StopTasksAsync(stopped.ToArray(), null, reason, now, ct);

        var rows = await DispatchQueries.CollectAsync(DispatchQueries.ByIds(db, ids), ct);
        return rows.Select(row => new Failure(row.Attach(), row.Siblings,
            retry.Contains(row.Work.Id), row.Parent.Status == TaskState.Failed, reason)).ToArray();
    }

    private async Task FailRowsAsync(Guid[] ids, bool retry, string reason,
        DateTime now, byte[]? version, CancellationToken ct)
    {
        if (ids.Length == 0) return;
        var jobs = db.Subtasks.Where(s => ids.Contains(s.Id) &&
            (s.Status == SubtaskStatus.Executing || s.Status == SubtaskStatus.Assigned) &&
            !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null));
        jobs = version is null
            ? jobs.Where(s => s.Cooperative || s.NextHeartbeatDueAtUtc == null || s.NextHeartbeatDueAtUtc <= now)
            : jobs.Where(s => s.RowVersion == version);
        var phase = retry ? """{"phase":"pending","message":"Waiting for a new worker"}""" : """{"phase":"failed"}""";
        Expect(await jobs.ExecuteUpdateAsync(setters =>
        {
            setters.SetProperty(s => s.Status, retry ? SubtaskStatus.Pending : SubtaskStatus.Failed)
                .SetProperty(s => s.FailureReason, reason)
                .SetProperty(s => s.FailedAtUtc, now)
                .SetProperty(s => s.LastCommandAtUtc, now)
                .SetProperty(s => s.NextHeartbeatDueAtUtc, (DateTime?)null)
                .SetProperty(s => s.ExecutionStateJson, phase)
                .SetProperty(s => s.RequiresReassignment, retry);
            if (retry)
                setters.SetProperty(s => s.AssignedProviderId, (string?)null)
                    .SetProperty(s => s.DeviceId, (Guid?)null)
                    .SetProperty(s => s.AssignedAt, (DateTime?)null)
                    .SetProperty(s => s.StartedAt, (DateTime?)null)
                    .SetProperty(s => s.Progress, 0)
                    .SetProperty(s => s.ReassignmentRequestedAtUtc, now);
        }, ct), ids.Length);

        foreach (var id in ids)
            Append(id, retry ? "reassignment-requested" : "failure", reason, now);
    }

    internal async Task<string?> StopTasksAsync(Guid[] tasks, string? requester, string reason,
        DateTime now, CancellationToken ct, string? abandonedDigest = null)
    {
        var changed = await db.Tasks.Where(t => tasks.Contains(t.Id) &&
                (requester == null || t.UserId == requester && (abandonedDigest == null
                    ? t.User.IsActive
                    : t.SubmissionSha256 == abandonedDigest && t.Type == TaskType.Inference &&
                        t.Subtasks.Any(s => s.Cooperative && s.ShardIndex == 0))) &&
                t.Status != TaskState.Completed && t.Status != TaskState.Failed)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.Status, TaskState.Failed)
                .SetProperty(t => t.UpdatedAt, now), ct);
        if (changed == 0 && requester is not null) return null;
        Expect(changed, tasks.Length);

        await db.ExecutionLeases.Where(l => tasks.Contains(l.Subtask.TaskId) && l.ReleasedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ReleasedAtUtc, now), ct);
        await db.ExecutionPlans.Where(p => tasks.Contains(p.TaskId) && p.Status != ExecutionPlanStatus.Completed)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.Status, ExecutionPlanStatus.Failed)
                .SetProperty(p => p.CompletedAtUtc, now), ct);

        if (requester is not null)
        {
            // EF has no insert-from-query operator. Keep cancellation of a large graph set-based.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 INSERT INTO [SubtaskTimelineEvents] ([Id], [SubtaskId], [EventType], [Message], [CreatedAtUtc])
                 SELECT NEWID(), [s].[Id], N'cancellation', {reason}, {now}
                 FROM [Subtasks] AS [s] JOIN [Tasks] AS [t] ON [t].[Id] = [s].[TaskId]
                 WHERE [s].[TaskId] = {tasks.Single()} AND [t].[UserId] = {requester}
                     AND [s].[Status] IN ({(int)SubtaskStatus.Pending}, {(int)SubtaskStatus.Assigned}, {(int)SubtaskStatus.Executing})
                 """, ct);
        }

        await db.Subtasks.Where(s => tasks.Contains(s.TaskId) &&
                (s.Status == SubtaskStatus.Pending || s.Status == SubtaskStatus.Assigned ||
                    s.Status == SubtaskStatus.Executing || s.RequiresReassignment))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.Status, SubtaskStatus.Failed)
                .SetProperty(s => s.FailureReason, reason)
                .SetProperty(s => s.ExecutionStateJson, """{"phase":"failed"}""")
                .SetProperty(s => s.FailedAtUtc, now).SetProperty(s => s.LastCommandAtUtc, now)
                .SetProperty(s => s.RequiresReassignment, false)
                .SetProperty(s => s.NextHeartbeatDueAtUtc, (DateTime?)null), ct);
        return reason;
    }
}
