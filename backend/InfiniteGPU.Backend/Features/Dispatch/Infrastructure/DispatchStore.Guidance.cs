using System.Text.Json;
using InfiniteGPU.Backend.Data;
using Subtask = InfiniteGPU.Backend.Data.Entities.Subtask;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Transport;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private sealed record GuidancePartner(Guid Id, byte[] Version, string Parameters);

    // Both probes run only under the existing task lock. Use signed, live
    // leases on the way in, and re-check the provisional version at commit.
    private sealed record GuidanceOwner(string Parameters, Guid Device, string? Connection);

    private static readonly Func<AppDbContext, Guid, Guid, Guid, Guid, Guid, DateTime, CancellationToken,
        Task<GuidanceOwner?>> GuidanceProducer = EF.CompileAsyncQuery((AppDbContext context, Guid source, Guid task,
            Guid stage, Guid plan, Guid device, DateTime now, CancellationToken ct) =>
        context.ExecutionLeases.TagWith("Dispatch.GuidanceProducer").AsNoTracking()
            .Where(l => l.SubtaskId == source && l.Subtask.TaskId == task && l.Subtask.Pipeline &&
                l.Subtask.PendingActivationId == null && l.Subtask.ExecutionStageId == stage &&
                l.Subtask.BatchGroupId == plan && l.DeviceId != device &&
                (l.Subtask.Status == SubtaskStatus.Executing || l.Subtask.Status == SubtaskStatus.Assigned) &&
                l.ReleasedAtUtc == null && l.ExpiresAtUtc > now && l.DeviceId == l.Subtask.DeviceId &&
                l.ProviderUserId == l.Subtask.AssignedProviderId && l.Device.IsConnected && l.Device.Provider.IsActive &&
                l.Device.ProviderUserId == l.ProviderUserId && l.Device.LastConnectionId != null)
            .Select(l => new GuidanceOwner(l.Subtask.Params, l.DeviceId, l.Device.LastConnectionId))
            .SingleOrDefault());

    private static readonly Func<AppDbContext, Guid, Guid, Guid, Guid, Guid, CancellationToken,
        Task<GuidancePartner?>> GuidancePrediction = EF.CompileAsyncQuery((AppDbContext context, Guid source,
            Guid task, Guid stage, Guid plan, Guid device, CancellationToken ct) =>
        context.Subtasks.TagWith("Dispatch.GuidancePrediction").AsNoTracking()
            .Where(s => s.Pipeline && s.PendingActivationId == source && s.TaskId == task &&
                s.ExecutionStageId == stage && s.BatchGroupId == plan &&
                s.Status == SubtaskStatus.Executing && s.DeviceId != null && s.DeviceId != device &&
                s.MeterJson != null && s.ResultsJson != null && !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null))
            .Select(s => new GuidancePartner(s.Id, s.RowVersion, s.Params)).SingleOrDefault());

    // The existing parent lock serializes reservation, expiry and settlement.
    // The negative prediction is a provisional receiver. It never advances the
    // pipeline or submits a file, and cannot be granted by the ordinary queue.
    internal async Task<ActivationAssignment?> ReserveGuidanceAsync(WorkerLease leader, CancellationToken ct)
    {
        if (!LiveWorkers.SupportsGuidance(leader.DeviceId) || !LiveWorkers.AllowsActivations(leader)) return null;
        var work = await GetLeaseAsync(leader, ct);
        if (work is not { Pipeline: true, Metered: true, Intermediate: true, Cooperative: false,
                GroupId: { } plan, StageId: not null, PendingActivationId: null, ActivationOfferJson: null } ||
            !work.Active(Now)) return null;
        var request = JsonSerializer.Deserialize<PipelineParameters>(work.Parameters, Json);
        if (request?.Partition is not { Input: not null } partition ||
            request.GuidanceSeat != null || request.Pipeline.Runtime != PipelineBundle.ComponentRuntime ||
            request.Pipeline.Limits is not { } limits || request.Passage != null || request.Assembly != null ||
            request.Pipeline.CheckpointHeaders != null) return null;
        partition.ValidateStages();
        var stage = partition.Stages[partition.Index];
        if (stage.Guidance is not { } profile || profile.Steps != limits.DiffusionSteps) return null;
        _ = GuidanceWire.Validate(profile, (long)limits.MaxActivationMiB << 20);
        var peers = LiveWorkers.ActivationPeers(leader, work.RequestorId, _limits.CandidateWindow, work.Mixed,
            guidance: true);
        if (peers.Length == 0) return null;

        var operation = await PipelineSuccessor(db, plan, partition.Index, ct);
        if (operation == null || operation.Id != work.StageId || operation.Terminal || operation.Decoder ||
            operation.Memory != stage.MemoryBytes || operation.Download != stage.DownloadBytes) return null;
        var receipt = Guid.NewGuid();
        var seat = new GuidanceSeat(GuidanceSeat.Session(receipt), false);
        var parameters = JsonSerializer.Serialize(request with { GuidanceSeat = seat }, Json);
        await LockParentsAsync([work.TaskId], Now, ct);
        var current = CurrentLease(leader, Now);
        Expect(await CurrentSubtask(leader).Where(s => s.RowVersion == work.Version && s.PendingActivationId == null &&
                s.ActivationOfferJson == null && current.Any(l => l.SubtaskId == s.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.Params, parameters), ct));

        var helper = request.Pipeline with { Inputs = [], Limits = limits with { DiffusionSeed = null } };
        var job = AddPipelineJob(work, operation, null, request with
        {
            Inputs = [], Pipeline = helper,
            Partition = partition with { Input = null }, GuidanceSeat = seat with { Negative = true }
        }, checked(work.ShardIndex + work.ShardCount), checked(2 * work.ShardCount), leader.SubtaskId);
        var spec = JsonSerializer.Deserialize<PipelineSpec>(work.Spec, Json)
            ?? throw new InvalidDataException("A guidance pair requires an immutable pipeline.");
        job.ExecutionSpecJson = JsonSerializer.Serialize(spec with { Pipeline = helper }, Json);
        await db.SaveChangesAsync(ct);
        var grants = await ReserveAsync(peers, "", job.Id, 1, ct, leader.SubtaskId);
        if (grants is not [{ } grant] || grant.Subtask.DeviceId == leader.DeviceId ||
            !LiveWorkers.AllowsActivations(leader) || !LiveWorkers.AllowsActivations(grant.ReceiverLease()) ||
            !LiveWorkers.SupportsGuidance(grant.Subtask.DeviceId!.Value)) return null;
        var active = await GetLeaseAsync(leader, ct);
        if (active == null || !active.Active(Now) || active.Parameters != parameters) return null;
        return new(grant, 0, 0, receipt);
    }

    // Receiving the direct receipt releases the assistant's resources. Its
    // measured work stays provisional until the leader's activation is durable.
    internal async Task<ActivationConfirmation?> ConfirmGuidanceAsync(WorkerLease helper,
        GuidanceReceiptDto proof, CancellationToken ct)
    {
        if (!LiveWorkers.SupportsGuidance(helper.DeviceId, helper.ConnectionId) ||
            !LiveWorkers.AllowsActivations(helper)) return null;
        var work = await GetLeaseAsync(helper, ct);
        if (work is not { StageId: { } stage, GroupId: { } plan } ||
            CompletionPolicy.GuidanceReceipt(work, proof, Now) is not { } receipt) return null;
        await LockParentsAsync([work.TaskId], Now, ct);
        var now = Now;
        var active = await GuidanceProducer(db, proof.SourceId, work.TaskId, stage, plan, helper.DeviceId, now, ct);
        if (active == null || !LiveWorkers.SupportsGuidance(active.Device, active.Connection) ||
            JsonSerializer.Deserialize<PipelineParameters>(active.Parameters, Json)?.GuidanceSeat is not
                { Negative: false } seat || GuidanceSeat.Session(proof.Receipt) != seat.Scope) return null;

        await ReleaseAsync(helper, now, ct);
        Expect(await CurrentSubtask(helper).Where(s => s.PendingActivationId == proof.SourceId &&
                s.RowVersion == work.Version && s.ResultsJson == null && s.MeterJson == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.Status, SubtaskStatus.Executing)
                .SetProperty(s => s.StartedAt, s => s.StartedAt ?? work.Acquired)
                .SetProperty(s => s.DurationSeconds, receipt.Seconds)
                .SetProperty(s => s.MeterJson, receipt.MeterJson)
                .SetProperty(s => s.ResultsJson, receipt.Json)
                .SetProperty(s => s.Progress, 99)
                .SetProperty(s => s.LastCommandAtUtc, now)
                .SetProperty(s => s.NextHeartbeatDueAtUtc, (DateTime?)null)
                .SetProperty(s => s.ExecutionStateJson, """{"phase":"waiting-for-guidance"}"""), ct));
        return new(Completed: null);
    }

    private void ResetGuidanceAttempt(Subtask job, DateTime now)
    {
        var parameters = JsonSerializer.Deserialize<PipelineParameters>(job.Params, Json);
        if (parameters?.GuidanceSeat == null || parameters.Partition is not { } partition) return;
        if (parameters.GuidanceSeat.Negative) throw new ReservationConflictException();
        if (partition.Stages[partition.Index].Guidance is { Required: false })
        {
            parameters = parameters.SerialGuidance();
            Append(job.Id, "guidance-fallback", "Direct prediction interrupted. Replaying this phase on one PC.", now);
        }
        else parameters = parameters with { GuidanceSeat = null };
        job.Params = JsonSerializer.Serialize(parameters, Json);
    }

    private async Task<AcceptedResult> CommitGuidanceAsync(LeaseSnapshot work, AcceptedResult receipt,
        DateTime now, CancellationToken ct)
    {
        if (!work.Pipeline || !work.Parameters.StartsWith(GuidanceSeat.Marker, StringComparison.Ordinal)) return receipt;
        var assignment = JsonSerializer.Deserialize<PipelineParameters>(work.Parameters, Json);
        if (assignment?.GuidanceSeat == null) return receipt;
        if (assignment.GuidanceSeat.Negative || receipt.MeterJson == null || work.PendingActivationId.HasValue)
            throw new ReservationConflictException();
        var leader = work.Lease;
        if (work.StageId is not { } stage || work.GroupId is not { } plan) throw new ReservationConflictException();
        var row = await GuidancePrediction(db, leader.SubtaskId, work.TaskId, stage, plan, leader.DeviceId, ct);
        if (row == null || JsonSerializer.Deserialize<PipelineParameters>(row.Parameters, Json)?.GuidanceSeat !=
            (assignment.GuidanceSeat with { Negative = true })) throw new ReservationConflictException();
        Expect(await db.Subtasks.Where(s => s.Id == row.Id && s.PendingActivationId == leader.SubtaskId &&
                s.RowVersion == row.Version)
            .ExecuteUpdateAsync(setters => setters
            .SetProperty(s => s.PendingActivationId, (Guid?)null)
            .SetProperty(s => s.Status, SubtaskStatus.Completed)
            .SetProperty(s => s.Progress, 100)
            .SetProperty(s => s.CompletedAt, now)
            .SetProperty(s => s.LastCommandAtUtc, now)
            .SetProperty(s => s.ExecutionStateJson, """{"phase":"completed"}"""), ct));
        Append(row.Id, "completion", "Guidance prediction acknowledged by both workers", now);
        var meter = JsonSerializer.Deserialize<Meter>(receipt.MeterJson) ?? throw new ReservationConflictException();
        return receipt with { MeterJson = JsonSerializer.Serialize(meter with { Effort = meter.Effort / 2 }) };
    }
}
