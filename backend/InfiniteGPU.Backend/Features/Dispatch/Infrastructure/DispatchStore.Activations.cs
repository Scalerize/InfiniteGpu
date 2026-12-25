using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using Microsoft.EntityFrameworkCore;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    // One bit for the receiving worker. A stale connection cannot observe or release another attempt.
    private static readonly Func<AppDbContext, Guid, Guid, Guid, string, string, DateTime, CancellationToken,
        Task<bool?>> ActivationReady =
        EF.CompileAsyncQuery((AppDbContext context, Guid lease, Guid job, Guid device, string provider,
            string connection, DateTime now, CancellationToken ct) =>
            context.ExecutionLeases.TagWith("Dispatch.ActivationReady").AsNoTracking()
                .Where(l => l.Id == lease && l.SubtaskId == job && l.DeviceId == device &&
                    l.ProviderUserId == provider && l.Device.ProviderUserId == provider &&
                    l.Device.IsConnected && l.Device.LastConnectionId == connection && l.Device.Provider.IsActive &&
                    l.ReleasedAtUtc == null && l.ExpiresAtUtc > now && l.Subtask.Pipeline &&
                    l.Subtask.DeviceId == device && l.Subtask.AssignedProviderId == provider &&
                    l.Subtask.Task.User.IsActive && l.Subtask.Task.Status == TaskState.InProgress &&
                    (l.Subtask.Status == SubtaskStatus.Executing || l.Subtask.Status == SubtaskStatus.Assigned))
                .Select(l => (bool?)(l.Subtask.PendingActivationId == null)).SingleOrDefault());

    internal Task<bool?> ActivationReadyAsync(WorkerLease lease, CancellationToken ct) =>
        ActivationReady(db, lease.LeaseId, lease.SubtaskId, lease.DeviceId, lease.ProviderId, lease.ConnectionId!, Now, ct);

    // Reuse the normal stage builder, match planner and lease transaction. No recipient means
    // a rollback: the existing completion path will materialize the stage after the blob PUT.
    internal async Task<IReadOnlyList<ActivationAssignment>?> ReserveActivationsAsync(ActivationProposal proposal,
        CancellationToken ct)
    {
        var (work, partition, receipt, count, peers) = proposal;
        var source = work.Lease;
        await LockParentsAsync([work.TaskId], Now, ct);
        var current = CurrentLease(source, Now);
        Expect(await CurrentSubtask(source).Where(s => s.RowVersion == work.Version && s.ActivationOfferJson == null &&
                current.Any(l => l.SubtaskId == s.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.LastCommandAtUtc, Now), ct));

        await ReleasePipelineAsync(work, receipt, ct, direct: true);
        if (await db.SaveChangesAsync(ct) == 0) return null;
        var grants = await ReserveAsync(peers, "", Guid.Empty, Math.Min(_limits.BatchSize, count),
            ct, source.SubtaskId);
        if (grants is not { Count: > 0 } || !LiveWorkers.AllowsActivations(source) ||
            grants.Any(g => !LiveWorkers.AllowsActivations(g.ReceiverLease()))) return null;
        var offer = new ActivationOffer(source.LeaseId, receipt, new ActivationSlot?[count]);
        var paired = new List<ActivationAssignment>(grants.Count);
        foreach (var grant in grants)
        {
            int output = offer.Slots.Length == 1 ? 0 : grant.Subtask.ShardIndex % partition.MaxWindows;
            int input = partition.Index + 2 == partition.Stages.Length ? partition.Window?.Index ?? 0 : 0;
            var slot = new ActivationSlot(grant.Subtask.Id, grant.LeaseId, Guid.NewGuid());
            if ((uint)output >= (uint)offer.Slots.Length || offer.Slots[output] != null)
                throw new InvalidDataException("Invalid activation grant.");
            offer.Slots[output] = slot;
            paired.Add(new(grant, output, input, slot.Receipt));
        }
        var manifest = JsonSerializer.Serialize(offer, Json);
        Expect(await CurrentSubtask(source).Where(s => s.ActivationOfferJson == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.ActivationOfferJson, manifest), ct));
        return paired;
    }

    private async Task AdmitReceiversAsync(Guid taskId, Guid sourceId, ActivationJoin? join, CancellationToken ct)
    {
        if (join != null)
        {
            if (await CompletedPassageCount(db, join.Stage, join.Plan, join.First, checked(join.First + join.Count), ct)
                != join.Count) return;
            sourceId = join.Gate;
        }
        var count = await db.Subtasks.Where(s => s.PendingActivationId == sourceId && s.TaskId == taskId && s.Pipeline)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.PendingActivationId, (Guid?)null), ct);
        if (count < 1) throw new ReservationConflictException();
    }

    // Only provisional, unbillable work can be removed. Its private leases and progress events
    // cascade with it. Never touch committed siblings or independent items in the same batch.
    private async Task DiscardActivationsAsync(Guid[] sources, CancellationToken ct)
    {
        var pending = db.Subtasks.Where(s => s.PendingActivationId != null && sources.Contains(s.PendingActivationId.Value) &&
            s.Pipeline && s.Status != SubtaskStatus.Completed && !s.Earnings.Any() && !s.Withdrawals.Any());
        await db.TaskItems.Where(i => pending.Any(s => s.TaskId == i.TaskId && s.Id == i.ResultSubtaskId))
            .ExecuteUpdateAsync(setters => setters.SetProperty(i => i.ResultSubtaskId, (Guid?)null), ct);
        await pending.ExecuteDeleteAsync(ct);
    }
}
