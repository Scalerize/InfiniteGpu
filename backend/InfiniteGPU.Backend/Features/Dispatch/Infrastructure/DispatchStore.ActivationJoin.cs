using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    // One restart point for a join with several non-durable parents. Rebuilding the initial
    // split keeps windows from different attempts out of the same model input.
    private static readonly Func<AppDbContext, Guid, Guid, int, CancellationToken, Task<Guid?>> ActivationSplit =
        EF.CompileAsyncQuery((AppDbContext context, Guid task, Guid plan, int item, CancellationToken ct) =>
            context.Subtasks.TagWith("Dispatch.ActivationSplit").AsNoTracking()
                .Where(s => s.TaskId == task && s.BatchGroupId == plan && s.ShardIndex == item && s.Pipeline &&
                    s.ExecutionStage!.Index == 0 && s.Status == SubtaskStatus.Completed && s.ReceiptJson == null)
                .Select(s => (Guid?)s.Id).SingleOrDefault());

    private sealed record JoinProposal(Guid Job, Guid Lease, Guid Device, string Provider, string Connection,
        byte[] Version, string Manifest);

    // All producers have already submitted their signed-in reports. No lock is held during
    // the short rendezvous. Revalidate every lease and its exact version in one guarded write.
    internal async Task<ActivationAssignment[]?> ReserveActivationJoinAsync(ActivationProposal[] parts,
        CancellationToken ct)
    {
        var (work, partition, receipt, _, peers) = parts[0];
        var window = partition.Window!;
        var plan = work.GroupId!.Value;
        var gate = work.Lease.SubtaskId;
        var first = checked(window.Item * partition.MaxWindows);
        if (window.Count != parts.Length || parts.Length > _limits.BatchSize ||
            partition.Index + 2 != partition.Stages.Length) return null;
        var inputs = new PipelineActivation[parts.Length];
        var devices = new HashSet<Guid>();
        for (int i = 0; i < parts.Length; ++i)
        {
            var part = parts[i];
            var source = part.Work;
            if (source.TaskId != work.TaskId || source.StageId != work.StageId || source.GroupId != plan ||
                source.ShardIndex != first + i || part.OutputCount != 1 || part.Partition.Window != (window with { Index = i }) ||
                part.Partition.Index != partition.Index || !LiveWorkers.AllowsActivations(source.Lease)) return null;
            inputs[i] = Artifact(part.Result.Json);
            devices.Add(source.Lease.DeviceId);
        }

        var candidates = peers.Where(id => !devices.Contains(id)).ToArray();
        if (candidates.Length == 0) return null;
        await LockParentsAsync([work.TaskId], Now, ct);
        if (await ActivationSplit(db, work.TaskId, plan, window.Item, ct) is not { } root) return null;
        await ReleasePipelineAsync(work, receipt, ct, direct: true, joined: inputs);
        if (await db.SaveChangesAsync(ct) == 0) return null;
        var grants = await ReserveAsync(candidates, "", Guid.Empty, 1, ct, gate);
        if (grants is not [var grant] || !LiveWorkers.AllowsActivations(grant.ReceiverLease())) return null;

        var join = new ActivationJoin(gate, plan, work.StageId!.Value, first, window.Count);
        var proposals = new JoinProposal[parts.Length];
        var routes = new ActivationAssignment[parts.Length];
        for (int i = 0; i < parts.Length; ++i)
        {
            var producer = parts[i].Work.Lease;
            var slot = new ActivationSlot(grant.Subtask.Id, grant.LeaseId, Guid.NewGuid());
            var offer = new ActivationOffer(producer.LeaseId, parts[i].Result, [slot], join);
            proposals[i] = new(producer.SubtaskId, producer.LeaseId, producer.DeviceId, producer.ProviderId,
                producer.ConnectionId!, parts[i].Work.Version, JsonSerializer.Serialize(offer, Json));
            routes[i] = new(grant, 0, i, slot.Receipt);
        }

        // OPENJSON returns a binary value from a hex string. Do not copy lease credentials
        // or the validated reports into the receiver's pipeline parameters.
        var payload = JsonSerializer.Serialize(proposals.Select(p => new
        {
            p.Job, p.Lease, p.Device, p.Provider, p.Connection, Version = Convert.ToHexString(p.Version), p.Manifest
        }));
        var batch = db.Database.SqlQuery<JoinProposal>($"""
            SELECT [Job], [Lease], [Device], [Provider], [Connection], CONVERT(binary(8), [Version], 2) AS [Version], [Manifest]
            FROM OPENJSON({payload}) WITH ([Job] uniqueidentifier, [Lease] uniqueidentifier, [Device] uniqueidentifier,
                [Provider] nvarchar(450), [Connection] nvarchar(128), [Version] varchar(16), [Manifest] nvarchar(max))
            """);
        var now = Now;
        var active = from s in db.Subtasks
                     join l in db.ExecutionLeases on s.Id equals l.SubtaskId
                     join p in batch on l.Id equals p.Lease
                     where s.TaskId == work.TaskId && s.Id == p.Job && s.RowVersion == p.Version &&
                           s.DeviceId == p.Device && s.AssignedProviderId == p.Provider &&
                           s.PendingActivationId == null && s.ActivationOfferJson == null &&
                           (s.Status == SubtaskStatus.Executing || s.Status == SubtaskStatus.Assigned) &&
                           l.ReleasedAtUtc == null && l.ExpiresAtUtc > now && l.DeviceId == p.Device &&
                           l.ProviderUserId == p.Provider && l.Device.ProviderUserId == p.Provider &&
                           l.Device.IsConnected && l.Device.Provider.IsActive &&
                           EF.Functions.Collate(l.Device.LastConnectionId!, "Latin1_General_100_BIN2") == p.Connection
                     select new { Job = s, p.Manifest };
        Expect(await active.ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.Job.LastCommandAtUtc, now)
            .SetProperty(x => x.Job.DirectActivationId, root)
            .SetProperty(x => x.Job.ActivationOfferJson, x => x.Manifest), ct), parts.Length);
        return routes;
    }
}
