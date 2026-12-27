using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using Microsoft.EntityFrameworkCore;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

internal sealed record GroupSubmission(WorkerLease Lease, SubmitResultDto Result, string Json);
internal sealed class GroupSettlementRefusedException : Exception;

public sealed partial class DispatchStore
{
    internal async Task<IReadOnlyList<Completion>?> CompleteGroupAsync(
        IReadOnlyDictionary<Guid, GroupSubmission> submissions, CancellationToken ct)
    {
        var ids = submissions.Keys.ToArray();
        var rows = await DispatchQueries.CollectAsync(DispatchQueries.Group(db, ids), ct);
        if (rows.Count != submissions.Count) return null;
        var taskId = rows[0].TaskId;
        var requester = rows[0].RequestorId;
        var seen = new HashSet<int>();
        var fresh = new List<(WorkerLease Lease, AcceptedResult Receipt)>(rows.Count);
        foreach (var row in rows)
        {
            var lease = row.Lease;
            if (row.TaskId != taskId || row.GroupId != taskId || row.ShardCount != rows.Count ||
                row.ShardIndex < 0 || row.ShardIndex >= rows.Count || !seen.Add(row.ShardIndex) ||
                !submissions.TryGetValue(lease.LeaseId, out var participant) || participant.Lease != lease) return null;
            if (row.Status == SubtaskStatus.Completed && row.Released.HasValue &&
                string.Equals(row.PreviousResult, participant.Json, StringComparison.Ordinal)) continue;

            if (row.ProtocolVersion < DecoderPlacement.Zip64Protocol && !LanguageStore.LegacyReaderAccepts(row.Spec))
                return null;
            var receipt = CompletionPolicy.Validate(row, lease.SubtaskId, participant.Result.Metrics, participant.Json, Now);
            if (receipt is null) return null;
            fresh.Add((lease, receipt));
        }

        // Retrying the identical barrier after an uncertain SQL commit must not pay anyone twice.
        if (fresh.Count == 0) return [];
        if (fresh.Count != rows.Count) return null;
        var debit = fresh.Sum(p => p.Receipt.RequesterAmount);
        var legacy = debit > 0
            ? await RunAdmission.CheckLegacyDebitAsync(db, requester, debit, ct)
                ?? throw new GroupSettlementRefusedException()
            : null;
        await LockParentsAsync([taskId], Now, ct);
        var now = Now;
        await CloseGroupLeasesAsync(taskId, fresh, now, ct);
        await StoreGroupResultsAsync(taskId, fresh, now, ct);

        var changes = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var (lease, receipt) in fresh)
        {
            Append(lease.SubtaskId, "completion", "Distributed execution completed", now);
            if (receipt.ProviderAmount == 0) continue;
            AddLedger(lease, taskId, receipt, requester, now);
            changes[lease.ProviderId] = changes.GetValueOrDefault(lease.ProviderId) + receipt.ProviderAmount;
            changes[requester] = changes.GetValueOrDefault(requester) - receipt.RequesterAmount;
        }
        if (changes.Count > 0) await UpdateBalancesAsync(changes, ct, legacy);
        bool media = rows[0].StageId.HasValue;
        bool terminalGroup = !rows[0].Intermediate;
        if (rows.Any(row => row.StageId != rows[0].StageId))
            throw new InvalidDataException("Mismatched decoder stage.");
        if (!terminalGroup)
        {
            // The predictor barrier closes only these leases. The original hold and task stay
            // open until every codec result is accepted in the existing pipeline transaction.
            var leader = rows.Single(row => row.ShardIndex == 0);
            await ReleaseCodecAsync(leader, submissions[leader.Lease.LeaseId].Json, ct);
        }
        else if (media)
        {
            var terminal = rows[0].StageId;
            Expect(await db.ExecutionPlans.Where(p => p.TaskId == taskId && p.Status == ExecutionPlanStatus.Running &&
                    p.MediaDecoderJson != null && p.Stages.Any(s => s.Id == terminal && s.IsTerminal))
                .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.Status, ExecutionPlanStatus.Completed)
                    .SetProperty(p => p.CompletedAtUtc, now).SetProperty(p => p.MediaDecoderJson, (string?)null), ct));
        }
        if (terminalGroup)
        {
            if (rows[0].Metered) await SettleMeteredAsync(taskId, now, ct);
            Expect(await db.Tasks.Where(t => t.Id == taskId && t.Status == TaskState.InProgress &&
                    t.Subtasks.Count(s => !media || s.Cooperative) == rows.Count &&
                    !t.Subtasks.Any(s => s.Status != SubtaskStatus.Completed))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(t => t.Status, TaskState.Completed)
                    .SetProperty(t => t.CompletionPercent, 100m)
                    .SetProperty(t => t.UpdatedAt, now)
                    .SetProperty(t => t.CompletedAt, now), ct));
        }
        await db.SaveChangesAsync(ct);
        var jobs = rows.Select(r => r.Lease.SubtaskId).ToArray();
        var completed = await DispatchQueries.CollectAsync(DispatchQueries.ByIds(db, jobs), ct);
        Expect(completed.Count, rows.Count);
        return completed.OrderBy(row => row.Work.ShardIndex)
            .Select(row => new Completion(row.Attach(), row.Siblings, terminalGroup, false)).ToArray();
    }

    // EF cannot set a different constant per output row from an in-memory collection. OPENJSON
    // provides a parameterized rowset to the guarded ExecuteUpdate, without a loop of SQL calls.
    private sealed record SessionKey(Guid LeaseId, string ConnectionId);
    private sealed record JobResult(Guid LeaseId, Guid JobId, string Result, double Seconds,
        [property: Column(TypeName = "decimal(28,12)")] decimal? Credit, string? Meter);
    private sealed record BalanceChange(string UserId,
        [property: Column(TypeName = "decimal(28,12)")] decimal Delta);

    private async Task CloseGroupLeasesAsync(Guid taskId, IReadOnlyList<(WorkerLease Lease, AcceptedResult Receipt)> batch,
        DateTime now, CancellationToken ct)
    {
        var keys = JsonSerializer.Serialize(batch.Select(p => new SessionKey(p.Lease.LeaseId, p.Lease.ConnectionId!)));
        var sessions = db.Database.SqlQuery<SessionKey>($"""
            SELECT [LeaseId], [ConnectionId] FROM OPENJSON({keys})
            WITH ([LeaseId] uniqueidentifier, [ConnectionId] nvarchar(128))
            """);
        var updates = from lease in db.ExecutionLeases
                      join session in sessions on lease.Id equals session.LeaseId
                      where lease.ReleasedAtUtc == null && lease.ExpiresAtUtc > now &&
                          lease.Device.IsConnected && lease.Device.SupportsLanguage && lease.Device.Provider.IsActive &&
                          lease.Device.LastConnectionId == session.ConnectionId &&
                          lease.Device.ProviderUserId == lease.ProviderUserId &&
                          lease.Subtask.TaskId == taskId && lease.Subtask.Cooperative && lease.Subtask.Task.User.IsActive &&
                          lease.Subtask.DeviceId == lease.DeviceId && lease.Subtask.AssignedProviderId == lease.ProviderUserId
                      select lease;
        Expect(await updates.ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ReleasedAtUtc, now), ct), batch.Count);
    }

    private async Task StoreGroupResultsAsync(Guid taskId,
        IReadOnlyList<(WorkerLease Lease, AcceptedResult Receipt)> batch, DateTime now, CancellationToken ct)
    {
        var values = JsonSerializer.Serialize(batch.Select(p => new JobResult(
            p.Lease.LeaseId, p.Lease.SubtaskId, p.Receipt.Json, p.Receipt.Seconds,
            p.Receipt.MeterJson == null ? p.Receipt.ProviderAmount : null, p.Receipt.MeterJson)));
        var results = db.Database.SqlQuery<JobResult>($"""
            SELECT [LeaseId], [JobId], [Result], [Seconds], [Credit], [Meter] FROM OPENJSON({values})
            WITH ([LeaseId] uniqueidentifier, [JobId] uniqueidentifier, [Result] nvarchar(max),
                  [Seconds] float, [Credit] decimal(28,12), [Meter] nvarchar(max))
            """);
        var updates = from job in db.Subtasks
                      join result in results on job.Id equals result.JobId
                      join lease in db.ExecutionLeases on result.LeaseId equals lease.Id
                      where job.TaskId == taskId && job.Cooperative &&
                          (job.Status == SubtaskStatus.Assigned || job.Status == SubtaskStatus.Executing) &&
                          job.AssignedProviderId == lease.ProviderUserId && job.DeviceId == lease.DeviceId &&
                          lease.SubtaskId == job.Id && lease.ReleasedAtUtc == now &&
                          !job.Earnings.Any() && !job.Withdrawals.Any()
                      select new { Job = job, Result = result, Lease = lease };

        Expect(await updates.ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.Job.Status, SubtaskStatus.Completed)
            .SetProperty(row => row.Job.Progress, 100)
            .SetProperty(row => row.Job.CompletedAt, now)
            .SetProperty(row => row.Job.StartedAt, row => row.Job.StartedAt ?? row.Lease.AcquiredAtUtc)
            .SetProperty(row => row.Job.LastHeartbeatAtUtc, now)
            .SetProperty(row => row.Job.LastCommandAtUtc, now)
            .SetProperty(row => row.Job.NextHeartbeatDueAtUtc, (DateTime?)null)
            .SetProperty(row => row.Job.ResultsJson, row => row.Result.Result)
            .SetProperty(row => row.Job.DurationSeconds, row => row.Result.Seconds)
            .SetProperty(row => row.Job.MeterJson, row => row.Result.Meter)
            .SetProperty(row => row.Job.CostUsd, row => row.Result.Credit)
            .SetProperty(row => row.Job.ExecutionStateJson, """{"phase":"completed"}"""), ct), batch.Count);
    }

    private async Task UpdateBalancesAsync(Dictionary<string, decimal> changes, CancellationToken ct,
        RunAdmission.LegacyDebit? legacy = null)
    {
        var accounts = changes.Keys.Order(StringComparer.Ordinal).ToArray();
        var values = JsonSerializer.Serialize(accounts.Select(id => new BalanceChange(id, changes[id])));
        var deltas = db.Database.SqlQuery<BalanceChange>($"""
            SELECT [UserId], [Delta] FROM OPENJSON({values})
            WITH ([UserId] nvarchar(450), [Delta] decimal(28,12))
            """);
        IQueryable<Data.Entities.ApplicationUser> participants = db.Users;
        if (accounts.Length <= 1024) participants = participants.Where(u => accounts.Contains(u.Id));
        var updates = from user in participants
                      join change in deltas on user.Id equals change.UserId
                      where user.IsActive && (change.Delta > 0 || user.Balance >= -change.Delta)
                      select new { User = user, Change = change };
        var stamp = Guid.NewGuid().ToString();
        if (legacy != null)
        {
            // A concurrent hold invalidates the snapshot. Roll back and re-evaluate the whole group.
            Expect(await db.Users.Where(u => u.Id == legacy.Owner && u.IsActive && u.ConcurrencyStamp == legacy.Stamp &&
                    u.Balance >= legacy.RequiredBalance)
                .ExecuteUpdateAsync(setters => setters.SetProperty(u => u.ConcurrencyStamp, stamp), ct));
        }
        var changed = await updates.ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.User.Balance, row => row.User.Balance + row.Change.Delta)
            .SetProperty(row => row.User.ConcurrencyStamp, stamp), ct);
        // A missing active account or an exhausted balance is a settlement refusal, never
        // a reason to run the same model again. Throw to roll back every possible credit.
        if (changed != changes.Count) throw new GroupSettlementRefusedException();
    }
}
