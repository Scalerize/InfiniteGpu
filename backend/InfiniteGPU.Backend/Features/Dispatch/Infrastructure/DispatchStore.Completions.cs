using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Pricing.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    internal async Task<bool> StartCompletionAsync(
        WorkerLease lease, LeaseSnapshot work, AcceptedResult receipt, CancellationToken ct)
    {
        if (receipt.Compiler && !await DispatchQueries.HasPlan(db, work.TaskId, lease.SubtaskId, lease.LeaseId, ct))
            return false;
        RunAdmission.LegacyDebit? legacy = null;
        if (receipt.ProviderAmount > 0)
        {
            legacy = await RunAdmission.CheckLegacyDebitAsync(db, work.RequestorId, receipt.RequesterAmount, ct);
            if (legacy == null) return false;
        }
        await LockParentsAsync([work.TaskId], Now, ct);
        var now = Now;
        receipt = await CommitGuidanceAsync(work, receipt, now, ct);
        await ReleaseAsync(lease, now, ct, work.TrainingRegion);
        await WriteCompletionAsync(lease, work.TaskId, work.Version, work.Acquired, receipt, now, ct);
        if (legacy != null) await SettleAsync(lease, work, receipt, legacy, now, ct);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task WriteCompletionAsync(WorkerLease lease, Guid taskId, byte[] version, DateTime acquired,
        AcceptedResult receipt, DateTime now, CancellationToken ct)
    {
        Expect(await CurrentSubtask(lease)
            .Where(s => !s.Cooperative && s.PendingActivationId == null && s.RowVersion == version && s.TaskId == taskId &&
                !s.Earnings.Any() && !s.Withdrawals.Any())
            .ExecuteUpdateAsync(setters =>
            {
                if (receipt.RegionSpec is { } spec) setters.SetProperty(s => s.ExecutionSpecJson, spec);
                setters.SetProperty(s => s.ResultsJson, receipt.Json)
                .SetProperty(s => s.ActivationOfferJson, (string?)null)
                .SetProperty(s => s.Status, SubtaskStatus.Completed)
                .SetProperty(s => s.CompletedAt, now)
                .SetProperty(s => s.StartedAt, s => s.StartedAt ?? acquired)
                .SetProperty(s => s.LastHeartbeatAtUtc, now)
                .SetProperty(s => s.LastCommandAtUtc, now)
                .SetProperty(s => s.NextHeartbeatDueAtUtc, (DateTime?)null)
                .SetProperty(s => s.Progress, 100)
                .SetProperty(s => s.RequiresReassignment, false)
                .SetProperty(s => s.DurationSeconds, receipt.Seconds)
                .SetProperty(s => s.MeterJson, receipt.MeterJson)
                .SetProperty(s => s.CostUsd, receipt.MeterJson == null ? receipt.ProviderAmount : (decimal?)null)
                .SetProperty(s => s.ExecutionStateJson, """{"phase":"completed","onnxModelReady":true}""");
            }, ct));

        Append(lease.SubtaskId, "completion", "Worker completed the subtask", now);
    }

    private async Task SettleAsync(
        WorkerLease lease, LeaseSnapshot work, AcceptedResult receipt, RunAdmission.LegacyDebit legacy, DateTime now, CancellationToken ct)
    {
        // Both account updates, ledger rows, status, next stages and lease release commit or roll back together.
        // Rotate the concurrency stamp so an Identity write using a stale user cannot undo a ledger entry.
        var stamp = Guid.NewGuid().ToString();
        var debit = receipt.RequesterAmount;
        var credit = receipt.ProviderAmount;
        Expect(await db.Users.Where(u => u.IsActive &&
                (u.Id == work.RequestorId && u.ConcurrencyStamp == legacy.Stamp && u.Balance >= legacy.RequiredBalance ||
                 u.Id == lease.ProviderId))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(u => u.Balance, u => u.Id == work.RequestorId ? u.Balance - debit : u.Balance + credit)
                .SetProperty(u => u.ConcurrencyStamp, stamp), ct), 2);

        AddLedger(lease, work.TaskId, receipt, work.RequestorId, now);
    }

    private void AddLedger(WorkerLease lease, Guid taskId, AcceptedResult receipt, string requester, DateTime now)
        => AddLedger(lease.SubtaskId, lease.ProviderId, taskId, receipt.ProviderAmount, receipt.RequesterAmount, requester, now);

    private void AddLedger(Guid jobId, string providerId, Guid taskId, decimal credit, decimal debit, string requester, DateTime now)
    {
        if (providerId == requester)
            throw new InvalidOperationException("Personal work cannot produce a ledger entry.");
        db.Earnings.Add(new Earning
        {
            ProviderUserId = providerId, TaskId = taskId, SubtaskId = jobId,
            Amount = credit, Status = EarningStatus.Paid, CreatedAtUtc = now, PaidAtUtc = now
        });
        db.Withdrawals.Add(new Withdrawal
        {
            RequestorUserId = requester, TaskId = taskId, SubtaskId = jobId,
            Amount = debit, Status = WithdrawalStatus.Settled, CreatedAtUtc = now, SettledAtUtc = now
        });
    }

    internal async Task<Completion> FinishCompletionAsync(Guid subtaskId, Guid taskId, CancellationToken ct, Guid? pipelinePlan = null)
    {
        // A successor or training round created in the same transaction must be visible to the terminal check.
        await db.SaveChangesAsync(ct);
        if (!await DispatchQueries.HasIncomplete(db, taskId, ct))
        {
            var now = Now;
            if (pipelinePlan.HasValue)
                Expect(await db.ExecutionPlans.Where(p => p.Id == pipelinePlan.Value && p.TaskId == taskId &&
                        p.Status == ExecutionPlanStatus.Running)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.Status, ExecutionPlanStatus.Completed)
                        .SetProperty(p => p.CompletedAtUtc, now), ct));
            await SettleMeteredAsync(taskId, now, ct);
            Expect(await db.Tasks.Where(t => t.Id == taskId && t.Status != TaskState.Failed)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(t => t.Status, TaskState.Completed)
                    .SetProperty(t => t.CompletionPercent, 100m)
                    .SetProperty(t => t.UpdatedAt, now)
                    .SetProperty(t => t.CompletedAt, now), ct));
        }
        return await ReceiptAsync(subtaskId, false, ct);
    }

    internal async Task<Completion> ReceiptAsync(Guid subtaskId, bool replay, CancellationToken ct)
    {
        var row = await LoadAsync(subtaskId, ct);
        return new Completion(row.Attach(), row.Siblings, row.Parent.Status == TaskState.Completed, replay);
    }
}
