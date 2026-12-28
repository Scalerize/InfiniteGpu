using System.Data;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Templates.Domain;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Hardware = InfiniteGPU.Contracts.Models.HardwareCapabilitiesDto;
using ExecutionLease = InfiniteGPU.Backend.Data.Entities.ExecutionLease;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    internal async Task<Guid[]> PersonalWorkersAsync(CancellationToken ct)
    {
        var owners = await DispatchQueries.PersonalOwners(db, _limits.CandidateWindow).ToArrayAsync(ct);
        return LiveWorkers.OwnedBy(owners, _limits.CandidateWindow);
    }

    internal static async Task<bool> TryLockGrantAsync(Data.AppDbContext context, CancellationToken ct)
    {
        // Covers the dispatcher, direct claims and topology changes across live instances.
        var rc = new SqlParameter("@rc", SqlDbType.Int) { Direction = ParameterDirection.Output };
        await context.Database.ExecuteSqlRawAsync(
            """
            EXEC @rc = sys.sp_getapplock @Resource = 'InfiniteGPU:Dispatch:Grant',
                @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
            """, [rc], ct);
        return (int)rc.Value >= 0;
    }

    internal async Task<IReadOnlyList<Assignment>?> ReserveAsync(
        Guid[] devices, string providerId, Guid subtaskId, int take, CancellationToken ct,
        Guid? activationSource = null, bool personalOnly = false, DispatchWakeup? scan = null)
    {
        if (!PhoneSharingEnabled) devices = LiveWorkers.ExcludePhones(devices);
        if (devices.Length == 0) return [];
        if (!await TryLockGrantAsync(db, ct)) return null;

        var retryBefore = Now.AddSeconds(-_limits.SweepSeconds);
        var maxPairs = take * _limits.CandidateWindow;
        var cooperativeLimit = activationSource == null && providerId.Length == 0 && MaxSessions > 0 ? Math.Min(take, devices.Length) : 0;
        var pairs = await DispatchQueries.CollectAsync(DispatchQueries.Candidates(
            db, devices, subtaskId, providerId, retryBefore,
            _limits.CandidateWindow, maxPairs, cooperativeLimit, activationSource, personalOnly, null, electRegions: true), ct);
        var choices = new Dictionary<Guid, RegionChoice>();
        var since = Now.AddMinutes(-_limits.MaxProfileAgeMinutes);
        await GraphRanking.ApplyAsync(db, pairs, providerId.Length != 0, since, retryBefore, ct);
        await ElectRegionsAsync(pairs, choices, retryBefore, ct);
        var freeSessions = pairs.Any(p => p.Cooperative)
            ? MaxSessions - await DispatchQueries.ReservedSessions(db, MaxSessions, ct) : 0;
        var selected = MatchPlanner.Select(pairs, take, freeSessions);
        if (selected.Count == 0 && pairs.Any(p => p.Cooperative))
        {
            // Incomplete cooperative groups must not starve unrelated single-device jobs.
            pairs = await DispatchQueries.CollectAsync(DispatchQueries.Candidates(
                db, devices, subtaskId, providerId, retryBefore, _limits.CandidateWindow, maxPairs, 0,
                activationSource, personalOnly, null, electRegions: true), ct);
            choices.Clear();
            await GraphRanking.ApplyAsync(db, pairs, providerId.Length != 0, since, retryBefore, ct);
            await ElectRegionsAsync(pairs, choices, retryBefore, ct);
            selected = MatchPlanner.Select(pairs, take);
        }
        if (selected.Count == 0 && cooperativeLimit > 0 &&
            (scan == null ? LiveWorkers.SupportsLanguage(devices) : LiveWorkers.HasLanguage))
        {
            var changed = await RepartitionAsync(devices, scan == null ? cooperativeLimit : take,
                retryBefore, personalOnly, scan, ct);
            if (changed is { } group)
            {
                // Capacity reports can race with the new cut. Grant every stage through the ordinary
                // eligibility checks, or roll back the provisional topology with this transaction.
                var remaining = MaxSessions - await DispatchQueries.ReservedSessions(db, MaxSessions, ct);
                if (remaining <= 0) return null;
                // Filter the selected cohort before TOP. Older, incomplete
                // groups must not crowd a valid rank out of the result.
                pairs = await DispatchQueries.CollectAsync(DispatchQueries.Candidates(
                    db, group.Devices, subtaskId, providerId, retryBefore, take, take * group.Devices.Length, take,
                    activationSource, personalOnly, group.Task), ct);
                await GraphRanking.ApplyAsync(db, pairs, false, since, retryBefore, ct);
                selected = MatchPlanner.Select(pairs, take, remaining);
                if (selected.Count == 0) return null;
            }
        }
        if (selected.Count == 0) return [];

        var taskIds = selected.Select(p => p.TaskId).Distinct().ToArray();
        var now = Now;
        var due = now.AddSeconds(_limits.LeaseSeconds);
        Expect(await db.Tasks
            .Where(t => taskIds.Contains(t.Id) && t.Status != TaskState.Failed && t.Status != TaskState.Completed &&
                (t.RegionExpiresAtUtc == null || t.RegionExpiresAtUtc > now) &&
                t.User.IsActive && (t.Personal || t.User.Balance > 0))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(t => t.Status, TaskState.InProgress)
                .SetProperty(t => t.UpdatedAt, now)
                .SetProperty(t => t.CompletedAt, (DateTime?)null), ct), taskIds.Length);
        await LockSelectedWorkersAsync(selected, now, ct);
        if (choices.Count > 0) await BindRegionChoicesAsync(selected, choices, ct);

        var reservations = selected.ToDictionary(pair => pair.Id, pair => new ExecutionLease
        {
            SubtaskId = pair.Id, DeviceId = pair.DeviceId, ProviderUserId = pair.ProviderId,
            AcquiredAtUtc = now, ExpiresAtUtc = due
        });
        db.ExecutionLeases.AddRange(reservations.Values);
        foreach (var lease in reservations.Values)
            Append(lease.SubtaskId, "assignment", "Reserved by a worker", now);
        await db.SaveChangesAsync(ct);

        // Join the newly inserted leases so that assignments to different workers are one guarded UPDATE.
        var leaseIds = reservations.Values.Select(l => l.Id).ToArray();
        var writes = from job in db.Subtasks
                     join lease in db.ExecutionLeases on job.Id equals lease.SubtaskId
                     where leaseIds.Contains(lease.Id) && lease.ReleasedAtUtc == null &&
                           (job.Task.UserId == lease.ProviderUserId
                               ? job.Task.Personal || job.Task.Mixed
                               : !job.Task.Personal && !lease.Device.PersonalOnly) &&
                           (job.Status == SubtaskStatus.Pending ||
                            job.Status == SubtaskStatus.Failed && job.RequiresReassignment)
                     select new { Job = job, Lease = lease };

        var (gpuIds, npuIds, bothIds) = AutomaticOnnx.Allocate(selected);
        var pinnedGpu = selected.Where(p => p.PinnedChip == "gpu").Select(p => p.Id).ToArray();
        var pinnedNpu = selected.Where(p => p.PinnedChip == "npu").Select(p => p.Id).ToArray();
        Expect(await writes.ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.Job.AssignedProviderId, row => row.Lease.ProviderUserId)
            .SetProperty(row => row.Job.DeviceId, row => row.Lease.DeviceId)
            .SetProperty(row => row.Job.Status, SubtaskStatus.Assigned)
            .SetProperty(row => row.Job.Progress, 0)
            .SetProperty(row => row.Job.StartedAt, (DateTime?)null)
            .SetProperty(row => row.Job.CompletedAt, (DateTime?)null)
            .SetProperty(row => row.Job.AssignedAt, now)
            .SetProperty(row => row.Job.LastHeartbeatAtUtc, now)
            .SetProperty(row => row.Job.NextHeartbeatDueAtUtc, due)
            .SetProperty(row => row.Job.LastCommandAtUtc, now)
            .SetProperty(row => row.Job.RequiresReassignment, false)
            .SetProperty(row => row.Job.ReassignmentRequestedAtUtc, (DateTime?)null)
            .SetProperty(row => row.Job.FailureReason, (string?)null)
            .SetProperty(row => row.Job.FailedAtUtc, (DateTime?)null)
            .SetProperty(row => row.Job.ExecutionStateJson, row =>
                pinnedGpu.Contains(row.Job.Id) ? AutomaticOnnx.PinnedGpu :
                pinnedNpu.Contains(row.Job.Id) ? AutomaticOnnx.PinnedNpu :
                bothIds.Contains(row.Job.Id) ? AutomaticOnnx.Both :
                gpuIds.Contains(row.Job.Id) ? AutomaticOnnx.Gpu :
                npuIds.Contains(row.Job.Id) ? AutomaticOnnx.Npu : AutomaticOnnx.Cpu),
            ct), selected.Count);

        var rows = await DispatchQueries.CollectAsync(DispatchQueries.ByIds(db, reservations.Keys.ToArray()), ct);
        Expect(rows.Count, selected.Count);
        var byJob = selected.ToDictionary(p => p.Id);
        if (rows.Any(row => row.Work.Pipeline &&
                row.Work.ExecutionSpecJson.StartsWith(PipelineSpec.GuidancePrefix, StringComparison.Ordinal) &&
                !LiveWorkers.SupportsGuidance(byJob[row.Work.Id].DeviceId, byJob[row.Work.Id].ConnectionId)))
            return null;
        var budgets = await CompilerCapacitiesAsync(rows, now, ct);
        return rows.Select(row =>
        {
            var job = row.Attach();
            // These are detached notification snapshots. Deliver the private prompt and stop
            // strings once, to the leader after the WebSocket lease is checked again.
            if (job.Cooperative) job.Params = "{}";
            else if (job.Pipeline && job.OnnxModelBlobUri is { } uri && checkpointHeaders?.Invoke(uri) is { } headers)
                job.Params = AttachCheckpointHeaders(job.Params, uri, headers);
            var compiler = budgets?.GetValueOrDefault(job.Id);
            return new Assignment(job, row.Siblings, reservations[job.Id].Id, byJob[job.Id].ConnectionId)
            {
                CompilerCapacities = compiler?.Capacities,
                CompilerTensorBytes = compiler == null ? null :
                    CompilerTensorLimit(inference?.Value.MaxInputMiB, byJob[job.Id].ProtocolVersion),
                AllowIterationReuse = compiler?.CanRepeat == true,
                // The driver allowance is not extra graph memory.
                GraphBytes = row.GraphBytes ?? (byJob[job.Id].PinnedChip != null ? job.RequiredRamBytes : null)
            };
        }).ToArray();
    }

    private sealed record WorkerProfile(Guid DeviceId, string ProviderId, string ConnectionId,
        DateTime MeasuredAt, bool Language, int ProtocolVersion);

    private async Task LockSelectedWorkersAsync(IReadOnlyList<Candidate> selected, DateTime now, CancellationToken ct)
    {
        // The global grant lock serializes reservations, but live capacity reports and reconnects
        // remain independent. Compare the exact selected tuples in one guarded UPDATE. A mismatch
        // rolls back the complete batch so no rank is sent to a different or newly busy worker.
        var profiles = selected.GroupBy(p => new { p.DeviceId, p.ProviderId, p.ConnectionId, p.MeasuredAt })
            .Select(g => new WorkerProfile(g.Key.DeviceId, g.Key.ProviderId, g.Key.ConnectionId,
                g.Key.MeasuredAt, g.Any(p => p.Cooperative), g.Max(p => p.ProtocolVersion))).ToArray();
        var payload = JsonSerializer.Serialize(profiles);
        var expected = db.Database.SqlQuery<WorkerProfile>($"""
            SELECT [DeviceId], [ProviderId], [ConnectionId], [MeasuredAt], [Language], [ProtocolVersion] FROM OPENJSON({payload})
            WITH ([DeviceId] uniqueidentifier, [ProviderId] nvarchar(450), [ConnectionId] nvarchar(128),
                  [MeasuredAt] datetime2(7), [Language] bit, [ProtocolVersion] int)
            """);
        var current = from device in db.Devices
                      join profile in expected on device.Id equals profile.DeviceId
                      where device.IsConnected && device.ProtocolVersion == Hardware.ProfileProtocol && device.Provider.IsActive &&
                          device.ProtocolVersion == profile.ProtocolVersion && device.HardwareCapabilitiesJson != null &&
                          device.ProviderUserId == profile.ProviderId && device.CapabilitiesMeasuredAtUtc == profile.MeasuredAt &&
                          EF.Functions.Collate(device.LastConnectionId!, "Latin1_General_100_BIN2") == profile.ConnectionId &&
                          (!profile.Language || device.SupportsLanguage)
                      select device;
        // Cover direct accepts, stale candidates and a configuration reload during selection.
        if (!PhoneSharingEnabled)
            current = current.Where(d => !d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Phone));
        Expect(await current.ExecuteUpdateAsync(setters => setters.SetProperty(d => d.LastSeenAtUtc, now), ct), profiles.Length);
    }
}
