using InfiniteGPU.Backend.Data;
using Subtask = InfiniteGPU.Backend.Data.Entities.Subtask;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Templates.Domain;
using Microsoft.EntityFrameworkCore;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    internal async Task<Failure?> FailAsync(WorkerLease lease, string reason, CancellationToken ct,
        Func<Guid, bool>? stopAfterOutput = null, bool settlementRefused = false, bool sessionFault = false,
        bool room = false)
    {
        var work = room
            ? await DispatchQueries.RoomLease(db, lease.LeaseId, lease.SubtaskId, lease.DeviceId, lease.ProviderId, ct)
            : await GetLeaseAsync(lease, ct);
        if (work is null || work.Status is not (SubtaskStatus.Assigned or SubtaskStatus.Executing) ||
            (!room && !work.Active(Now))) return null;

        var now = Now;
        await LockParentsAsync([work.TaskId], now, ct);
        if (room)
        {
            Expect(await db.ExecutionLeases.Where(l => l.Id == lease.LeaseId && l.SubtaskId == lease.SubtaskId &&
                    l.ReleasedAtUtc == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ReleasedAtUtc, now), ct));
        }
        else await ReleaseAsync(lease, Now, ct);
        bool guidance = work.Pipeline && work.Parameters.StartsWith(GuidanceSeat.Marker, StringComparison.Ordinal);
        bool strict = work.Pipeline && work.Spec.StartsWith(PipelineSpec.GuidancePrefix, StringComparison.Ordinal);
        if (!settlementRefused && (guidance || strict))
            reason = guidance ? "The two PCs could not complete the paired guidance interval." :
                "Paired guidance needs two available, compatible PCs with a direct connection.";
        if (guidance && work.PendingActivationId is { } source)
        {
            // Only the leader owns a retry. The private direct connection will
            // also close, causing its whole interval to be replayed.
            var failed = await LoadAsync(lease.SubtaskId, ct);
            await DiscardActivationsAsync([source], ct);
            var job = failed.Attach();
            job.Status = SubtaskStatus.Failed;
            job.FailureReason = reason;
            return new Failure(job, failed.Siblings, false, false, reason);
        }
        var retry = !settlementRefused && work.Attempts < _limits.MaxAttempts;
        var terminalReason = settlementRefused || strict ? reason : "A required worker exhausted its retry budget";
        Dictionary<Guid, Guid> replacements;
        if (work.Cooperative)
        {
            var group = await DispatchQueries.CollectAsync(
                DispatchQueries.GroupJobs(db, [work.TaskId], now, work.ShardCount + 1), ct);
            Expect(group.Count, work.ShardCount);
            retry &= group.Where(x => sessionFault || x.Expired).All(x => x.Attempts < _limits.MaxAttempts);
            await RevokeGroupLeasesAsync([work.TaskId], now, ct);
            if (stopAfterOutput?.Invoke(work.TaskId) == true)
            {
                retry = false;
                terminalReason = reason = "The worker stopped after delivering partial output";
            }
            var ids = group.Select(x => x.SubtaskId).ToArray();
            replacements = await FailRowsAsync(ids, retry, reason, now, null, ct,
                settlementRefused || sessionFault ? [] : group.Where(x => !x.Expired && x.SubtaskId != lease.SubtaskId)
                    .Select(x => x.SubtaskId).ToHashSet(), settlementRefused, sessionFault);
        }
        else
            replacements = await FailRowsAsync([lease.SubtaskId], retry, reason, now, work.Version, ct, [], settlementRefused);

        if (work.ActivationOfferJson != null || guidance) await DiscardActivationsAsync([lease.SubtaskId], ct);
        if (!retry && (!work.Api || work.Cooperative))
            await StopTasksAsync([work.TaskId], null, terminalReason, now, ct);

        var row = await LoadAsync(replacements.GetValueOrDefault(lease.SubtaskId, lease.SubtaskId), ct);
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

        var offers = expired.Where(x => x.Offered || x.Guidance && x.PendingActivationId == null)
            .Select(x => x.SubtaskId).ToArray();
        // An expired producer invalidates its tentative receivers even if they expired in this sweep.
        var singles = expired.Where(x => x.CooperativeSize == 0 &&
            !(x.PendingActivationId is { } source && offers.Contains(source))).ToList();
        if (singles.Count != 0)
        {
            var singleIds = singles.Select(x => x.SubtaskId).ToArray();
            await db.ExecutionLeases.Where(l => singleIds.Contains(l.SubtaskId) && l.ReleasedAtUtc == null &&
                    l.ExpiresAtUtc <= now)
                .ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ReleasedAtUtc, now), ct);
            var helpers = singles.Where(x => x.Guidance && x.PendingActivationId != null).Select(x => x.SubtaskId).ToArray();
            if (helpers.Length != 0)
            {
                Expect(await db.Subtasks.Where(s => helpers.Contains(s.Id) && s.PendingActivationId != null && s.Pipeline &&
                        s.MeterJson == null && s.ResultsJson == null && !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null) &&
                        !s.Earnings.Any() && !s.Withdrawals.Any())
                    .ExecuteDeleteAsync(ct), helpers.Length);
                singles.RemoveAll(x => x.Guidance && x.PendingActivationId != null);
            }
        }

        var interrupted = new HashSet<Guid>();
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
                var attempts = group.Where(m => m.Expired).Max(m => m.Attempts);
                foreach (var member in group)
                    if (!member.Expired) interrupted.Add(member.SubtaskId);
                singles.AddRange(group.Select(m => seed with { SubtaskId = m.SubtaskId, Attempts = attempts }));
            }
            await RevokeGroupLeasesAsync(tasks, now, ct);
        }

        var ids = singles.Select(x => x.SubtaskId).ToArray();
        var stopped = singles.Where(x => !x.Terminal && !x.UpgradeCompiler &&
                (!x.Api || x.CooperativeSize > 0) && x.Attempts >= _limits.MaxAttempts)
            .Select(x => x.TaskId).ToHashSet();
        if (stopAfterOutput != null)
            foreach (var group in groups.Values)
                if (!group.Terminal && stopAfterOutput(group.TaskId)) stopped.Add(group.TaskId);
        var retry = singles.Where(x => !x.Terminal && !x.UpgradeCompiler && !stopped.Contains(x.TaskId) &&
            x.Attempts < _limits.MaxAttempts).Select(x => x.SubtaskId).ToHashSet();

        const string reason = "The worker stopped reporting progress";
        var replacements = await FailRowsAsync(retry.ToArray(), true, reason, now, null, ct, interrupted);
        const string upgrade = "The accelerator plan needs a worker that can verify its graph";
        HashSet<Guid>? upgradedIds = null;
        if (singles.Any(x => x.UpgradeCompiler))
        {
            // This lease was invalidated by the server upgrade. Keep earlier
            // failures, even when the interrupted lease was the last attempt.
            var previous = singles.Where(x => x.UpgradeCompiler && !x.Terminal && !stopped.Contains(x.TaskId))
                .ToDictionary(x => x.SubtaskId, x => Math.Max(0, x.Attempts - 1));
            var upgraded = await FailRowsAsync(previous.Keys.ToArray(), true, upgrade, now, null, ct, [],
                upgradeAttempts: previous);
            Expect(upgraded.Count, previous.Count);
            upgradedIds = upgraded.Values.ToHashSet();
            foreach (var (oldId, nextId) in upgraded)
            {
                retry.Add(oldId);
                replacements.Add(oldId, nextId);
            }
        }
        await FailRowsAsync(ids.Where(x => !retry.Contains(x)).ToArray(), false, reason, now, null, ct, interrupted);
        if (offers.Length > 0) await DiscardActivationsAsync(offers, ct);
        if (stopped.Count > 0) await StopTasksAsync(stopped.ToArray(), null, reason, now, ct);

        foreach (var (oldId, newId) in replacements)
            if (retry.Remove(oldId)) retry.Add(newId);
        // Do not notify consumers that the healthy ranks failed.
        var current = ids.Where(id => !interrupted.Contains(id))
            .Select(id => replacements.GetValueOrDefault(id, id)).ToArray();
        var rows = await DispatchQueries.CollectAsync(DispatchQueries.ByIds(db, current), ct);
        return rows.Select(row => new Failure(row.Attach(), row.Siblings,
            retry.Contains(row.Work.Id), row.Parent.Status == TaskState.Failed,
            upgradedIds?.Contains(row.Work.Id) == true ? upgrade : reason)).ToArray();
    }

    private sealed record NextJob(Guid OldId, Subtask Job);
    private static readonly Func<AppDbContext, Guid[], IAsyncEnumerable<NextJob>> ReplacementJobs =
        EF.CompileAsyncQuery((AppDbContext d, Guid[] ids) =>
            d.Subtasks.IgnoreQueryFilters().AsNoTracking()
                .Where(s => ids.Contains(s.Id) && s.ReplacedById != null)
                .Select(s => new NextJob(s.Id, new Subtask
                {
                    Id = s.ReplacedById!.Value, TaskId = s.TaskId, PreviousDeviceId = s.DeviceId,
                    PriorAttempts = s.PriorAttempts + 1, Pipeline = s.Pipeline, BatchGroupId = s.BatchGroupId,
                    PendingActivationId = s.PendingActivationId, DirectActivationId = s.DirectActivationId,
                    Cooperative = s.Cooperative, ExecutionStageId = s.ExecutionStageId, ShardIndex = s.ShardIndex,
                    ShardCount = s.ShardCount, ClientRequestId = s.ClientRequestId, RequiredRamBytes = s.RequiredRamBytes,
                    RequiredVideoMemoryBytes = s.RequiredVideoMemoryBytes, RequiredDiskBytes = s.RequiredDiskBytes,
                    RequiredComputeTops = s.RequiredComputeTops, RequiredNetworkMbps = s.RequiredNetworkMbps,
                    RequiresGpu = s.RequiresGpu, RequiresNpu = s.RequiresNpu, ResourceSafetyFactor = s.ResourceSafetyFactor,
                    Params = s.Params, ExecutionSpecJson = s.ExecutionSpecJson, OnnxModelBlobUri = s.OnnxModelBlobUri
                })));

    private async Task<Dictionary<Guid, Guid>> FailRowsAsync(Guid[] ids, bool retry, string reason,
        DateTime now, byte[]? version, CancellationToken ct, HashSet<Guid> interrupted, bool settlementRefused = false,
        bool sessionFault = false, IReadOnlyDictionary<Guid, int>? upgradeAttempts = null)
    {
        if (ids.Length == 0) return [];
        // A new transport session needs a fresh grant, but surviving ranks keep their identity
        // and retry budget. Never turn a healthy peer into a failed attempt.
        const string peerReason = "Interrupted because another worker stopped";
        if (retry && interrupted.Count != 0)
        {
            var paused = ids.Where(interrupted.Contains).ToArray();
            if (paused.Length != 0)
            {
                Expect(await db.Subtasks.Where(s => paused.Contains(s.Id) && s.Cooperative &&
                        (s.Status == SubtaskStatus.Executing || s.Status == SubtaskStatus.Assigned) &&
                        !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null))
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(s => s.Status, SubtaskStatus.Pending)
                        .SetProperty(s => s.PreferredDeviceId, s => s.DeviceId)
                        .SetProperty(s => s.PreviousDeviceId, (Guid?)null)
                        .SetProperty(s => s.DeviceId, (Guid?)null)
                        .SetProperty(s => s.AssignedProviderId, (string?)null)
                        .SetProperty(s => s.AssignedAt, (DateTime?)null)
                        .SetProperty(s => s.StartedAt, (DateTime?)null)
                        .SetProperty(s => s.NextHeartbeatDueAtUtc, (DateTime?)null)
                        .SetProperty(s => s.LastCommandAtUtc, now)
                        .SetProperty(s => s.RequiresReassignment, false)
                        .SetProperty(s => s.ExecutionStateJson, """{"phase":"waiting-for-peer"}"""), ct), paused.Length);
                foreach (var id in paused) Append(id, "peer-paused", peerReason, now);
                ids = ids.Except(paused).ToArray();
            }
        }
        var peers = retry ? Array.Empty<Guid>() : interrupted.ToArray();
        void Record(Guid id, string eventType)
        {
            if (interrupted.Contains(id)) Append(id, "interrupted", peerReason, now);
            else if (sessionFault) Append(id, "session-stopped", reason, now);
            else Append(id, settlementRefused ? "settlement-refused" : eventType, reason, now);
        }
        var jobs = db.Subtasks.Where(s => ids.Contains(s.Id) &&
            (s.Status == SubtaskStatus.Executing || s.Status == SubtaskStatus.Assigned) &&
            !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null));
        jobs = version is null
            ? jobs.Where(s => s.Cooperative || s.NextHeartbeatDueAtUtc == null || s.NextHeartbeatDueAtUtc <= now)
            : jobs.Where(s => s.RowVersion == version);
        var replacements = new Dictionary<Guid, Guid>();
        if (retry)
        {
            // Keep the worker, lease, outputs and timeline on their original row. Only the logical
            // work description moves to the pending attempt. NEWID is evaluated once per SQL row.
            var replace = upgradeAttempts == null ? jobs.Where(s => s.Task.PricingJson != null) : jobs;
            var changed = await replace.ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.Status, SubtaskStatus.Failed)
                .SetProperty(s => s.ReplacedById, s => Guid.NewGuid())
                .SetProperty(s => s.ActivationOfferJson, (string?)null)
                .SetProperty(s => s.FailureReason, s => peers.Contains(s.Id) ? peerReason : reason).SetProperty(s => s.FailedAtUtc, now)
                .SetProperty(s => s.NextHeartbeatDueAtUtc, (DateTime?)null)
                .SetProperty(s => s.RequiresReassignment, false)
                .SetProperty(s => s.ExecutionStateJson, """{"phase":"replaced"}"""), ct);
            if (changed > 0)
            {
                var next = await ReplacementJobs(db, ids).ToArrayAsync(ct);
                Expect(next.Length, changed);
                if (next.Any(row => row.Job.DirectActivationId != null))
                    await RestoreDirectInputsAsync(next, now, ct);
                if (interrupted.Count == 0) ReplanReplacements(next);
                var inserted = new HashSet<Guid>();
                foreach (var (oldId, job) in next)
                {
                    replacements.Add(oldId, job.Id);
                    Record(oldId, "replaced");
                    if (!inserted.Add(job.Id)) continue;
                    if (upgradeAttempts != null)
                    {
                        job.PriorAttempts = upgradeAttempts[oldId];
                        job.ExecutionSpecJson = PlanGraph.BindSlices(job.ExecutionSpecJson, null,
                            KernelRuntimeDto.Current.Profile) ?? throw new ReservationConflictException();
                    }
                    if (job.Pipeline && job.Params.StartsWith(GuidanceSeat.Marker, StringComparison.Ordinal))
                        ResetGuidanceAttempt(job, now);
                    job.CreatedAt = now;
                    job.RequiresReassignment = true;
                    job.ReassignmentRequestedAtUtc = now;
                    job.ExecutionStateJson = """{"phase":"pending","message":"Waiting for a new worker"}""";
                    db.Subtasks.Add(job);
                    Append(job.Id, "reassignment-requested", "Waiting for a new worker", now);
                }
                await db.SaveChangesAsync(ct);
                var remap = from item in db.TaskItems
                            join old in db.Subtasks.IgnoreQueryFilters() on item.ResultSubtaskId equals old.Id
                            where ids.Contains(old.Id) && old.ReplacedById != null && item.TaskId == old.TaskId
                            select new { Item = item, Old = old };
                var mapped = await remap.ExecuteUpdateAsync(setters => setters
                    .SetProperty(r => r.Item.ResultSubtaskId, r => r.Old.ReplacedById), ct);
                if (mapped < 0) throw new ReservationConflictException();
                if (changed == ids.Length) return replacements;
            }
        }
        var phase = retry ? """{"phase":"pending","message":"Waiting for a new worker"}""" : """{"phase":"failed"}""";
        Expect(await jobs.ExecuteUpdateAsync(setters =>
        {
            setters.SetProperty(s => s.Status, retry ? SubtaskStatus.Pending : SubtaskStatus.Failed)
                .SetProperty(s => s.ActivationOfferJson, (string?)null)
                .SetProperty(s => s.FailureReason, s => peers.Contains(s.Id) ? peerReason : reason)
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
        }, ct), ids.Length - replacements.Count);

        foreach (var id in ids)
            if (!replacements.ContainsKey(id)) Record(id, retry ? "reassignment-requested" : "failure");
        return replacements;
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
                .SetProperty(p => p.CompletedAtUtc, now).SetProperty(p => p.MediaDecoderJson, (string?)null), ct);

        if (requester is not null)
        {
            // EF has no insert-from-query operator. Keep cancellation of a large graph set-based.
            await db.Database.ExecuteSqlAsync(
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
                .SetProperty(s => s.ActivationOfferJson, (string?)null)
                .SetProperty(s => s.PendingActivationId, (Guid?)null)
                .SetProperty(s => s.ExecutionStateJson, """{"phase":"failed"}""")
                .SetProperty(s => s.FailedAtUtc, now).SetProperty(s => s.LastCommandAtUtc, now)
                .SetProperty(s => s.RequiresReassignment, false)
                .SetProperty(s => s.NextHeartbeatDueAtUtc, (DateTime?)null), ct);
        return reason;
    }
}
