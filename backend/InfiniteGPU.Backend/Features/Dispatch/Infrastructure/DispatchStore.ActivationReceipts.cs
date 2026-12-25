using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private sealed record SourceOffer(WorkerLease Lease, string Manifest, DateTime Acquired, byte[] Version, Guid Root);

    // The producer signed in and validated its full report before the handoff. Its connection
    // may disappear after the last byte. The original, unexpired attempt must still own the work.
    private static readonly Func<AppDbContext, Guid, Guid, DateTime, CancellationToken, Task<SourceOffer?>> ActivationSource =
        EF.CompileAsyncQuery((AppDbContext context, Guid task, Guid source, DateTime now, CancellationToken ct) =>
            context.ExecutionLeases.TagWith("Dispatch.ActivationSource").AsNoTracking()
                .Where(l => l.SubtaskId == source && l.Subtask.TaskId == task && l.Subtask.Pipeline &&
                    l.Subtask.ActivationOfferJson != null && l.ReleasedAtUtc == null && l.ExpiresAtUtc > now &&
                    l.Subtask.DeviceId == l.DeviceId && l.Subtask.AssignedProviderId == l.ProviderUserId &&
                    l.Device.ProviderUserId == l.ProviderUserId && l.Device.Provider.IsActive &&
                    (l.Subtask.Status == SubtaskStatus.Executing || l.Subtask.Status == SubtaskStatus.Assigned))
                .Select(l => new SourceOffer(new WorkerLease(l.SubtaskId, l.Id, l.DeviceId, l.ProviderUserId, null),
                    l.Subtask.ActivationOfferJson!, l.AcquiredAtUtc, l.Subtask.RowVersion,
                    l.Subtask.DirectActivationId ?? l.SubtaskId)).SingleOrDefault());

    // The final peer ACK can be lost after the hub committed delivery. Resolve that race
    // under the same task lock and fence any later receipt before issuing a fallback PUT.
    internal async Task<int[]?> ClaimActivationUploadsAsync(WorkerLease source, CancellationToken ct)
    {
        var job = await GetLeaseAsync(source, ct);
        if (job is not { Pipeline: true, Metered: true }) return null;
        if (job.Status == SubtaskStatus.Completed && job.Released != null) return [];
        if (!job.Active(Now) || job.ActivationOfferJson == null) return null;
        await LockParentsAsync([job.TaskId], Now, ct);
        var offer = ActivationOffer.Read(job.ActivationOfferJson);
        if (offer.ProducerLease != source.LeaseId) return null;
        var uploads = new List<int>();
        for (int i = 0; i < offer.Slots.Length; i++)
        {
            if (offer.Slots[i]?.Received == true) continue;
            offer.Slots[i] = null;
            uploads.Add(i);
        }
        var pending = JsonSerializer.Serialize(offer, Json);
        Expect(await CurrentSubtask(source).Where(s => s.RowVersion == job.Version)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.ActivationOfferJson, pending), ct));
        return uploads.ToArray();
    }

    internal async Task<ActivationConfirmation?> ConfirmActivationAsync(
        WorkerLease receiver, ActivationReceiptDto proof, CancellationToken ct)
    {
        var job = await GetLeaseAsync(receiver, ct);
        if (job is not { Pipeline: true, Metered: true } || !job.Active(Now) ||
            job.PendingActivationId == null || !LiveWorkers.AllowsActivations(receiver)) return null;

        await LockParentsAsync([job.TaskId], Now, ct);
        var source = await ActivationSource(db, job.TaskId, proof.SourceId, Now, ct);
        if (source == null || source.Lease.DeviceId == receiver.DeviceId) return null;
        var offer = ActivationOffer.Read(source.Manifest);
        var gate = offer.Join?.Gate ?? proof.SourceId;
        if (job.PendingActivationId != gate || source.Lease.LeaseId != offer.ProducerLease || offer.Result.MeterJson == null ||
            !offer.TryAcknowledge(job.TaskId, receiver, proof)) return null;

        var now = Now;
        var current = CurrentLease(receiver, now);
        Expect(await CurrentSubtask(receiver).Where(s => s.PendingActivationId == gate &&
                (s.DirectActivationId == null || offer.Join != null && s.DirectActivationId == source.Root) &&
                current.Any(l => l.SubtaskId == s.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.DirectActivationId, source.Root), ct));
        Append(receiver.SubtaskId, "direct-transfer", "Received and verified the input directly", now);
        if (offer.Slots.Any(slot => slot?.Received != true))
        {
            // Some windows may have no eligible peer. The producer still owns those uploads.
            var manifest = JsonSerializer.Serialize(offer, Json);
            Expect(await CurrentSubtask(source.Lease).Where(s => s.RowVersion == source.Version)
                .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.ActivationOfferJson, manifest), ct));
            return new(null);
        }

        // Every file has its own authenticated receiver. The producer need not return to
        // submit the result again. All accounting still takes place at terminal settlement.
        Expect(await db.ExecutionLeases.Where(l => l.Id == offer.ProducerLease && l.SubtaskId == proof.SourceId &&
                l.ReleasedAtUtc == null && l.ExpiresAtUtc > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ReleasedAtUtc, now), ct));
        await WriteCompletionAsync(source.Lease, job.TaskId, source.Version, source.Acquired,
            offer.PublishedResult(), now, ct);
        await AdmitReceiversAsync(job.TaskId, proof.SourceId, offer.Join, ct);
        return new(await FinishCompletionAsync(proof.SourceId, job.TaskId, ct, job.GroupId));
    }
}
