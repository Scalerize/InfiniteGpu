using System.Text.Json;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;

namespace InfiniteGPU.Backend.Shared.Services;

public sealed partial class TaskAssignmentService
{
    internal Task<ActivationAssignment?> ReserveGuidanceAsync(WorkerLease leader, CancellationToken ct) =>
        store.AtomicAsync(token => store.ReserveGuidanceAsync(leader, token), ct, retryConflict: true);

    internal async Task<bool> ConfirmGuidanceAsync(WorkerLease helper, GuidanceReceiptDto proof, CancellationToken ct)
    {
        var confirmation = await store.AtomicAsync(
            token => store.ConfirmGuidanceAsync(helper, proof, token), ct, retryConflict: true);
        if (confirmation == null) return false;
        wakeup.Signal();
        return true;
    }

    internal async Task<ActivationProposal?> PrepareActivationsAsync(WorkerLease source, SubmitResultDto proposal,
        CancellationToken ct)
    {
        if (LiveWorkers.Count < 2 || !LiveWorkers.AllowsActivations(source) ||
            !CompletionPolicy.TrySerialize(proposal, source, _limits.MaxResultBytes, out var json, out var files) ||
            files.Length == 0 || files.Any(f => f.Address is not { FileType: TaskUploadFileType.Output, FileExtension: "igpa" }))
            return null;

        var work = await store.GetLeaseAsync(source, ct);
        if (work is not { Pipeline: true, Metered: true, Cooperative: false, Intermediate: true,
                StageId: not null, GroupId: not null, ActivationOfferJson: null, PendingActivationId: null } ||
            CompletionPolicy.Validate(work, source.SubtaskId, proposal.Metrics, json, store.Now) is not { } receipt)
            return null;
        var peers = LiveWorkers.ActivationPeers(source, work.RequestorId, _limits.CandidateWindow, work.Mixed);
        if (peers.Length == 0) return null;
        var parameters = JsonSerializer.Deserialize<PipelineParameters>(work.Parameters, JsonSerializerOptions.Web);
        if (parameters?.Partition is not { } partition || partition.Index + 1 >= partition.Stages.Length) return null;
        // A paired block needs a durable input for the whole interval to be
        // replayable after either worker fails. Its output commits both roles.
        if (partition.Stages[partition.Index].Guidance != null || partition.Stages[partition.Index + 1].Guidance != null)
            return null;
        return new(work, partition, receipt, files.Length, peers);
    }

    internal async Task<IReadOnlyList<ActivationAssignment>> OfferActivationsAsync(WorkerLease source,
        SubmitResultDto proposal, CancellationToken ct) =>
        await PrepareActivationsAsync(source, proposal, ct) is { } ready ? await ReserveActivationsAsync(ready, ct) : [];

    internal async Task<IReadOnlyList<ActivationAssignment>> ReserveActivationsAsync(ActivationProposal proposal,
        CancellationToken ct) =>
        await store.AtomicAsync(token => store.ReserveActivationsAsync(proposal, token), ct) ?? [];

    internal Task<ActivationAssignment[]?> ReserveActivationJoinAsync(ActivationProposal[] proposals,
        CancellationToken ct) =>
        store.AtomicAsync(token => store.ReserveActivationJoinAsync(proposals, token), ct);

    internal async Task<ActivationConfirmation?> ConfirmActivationAsync(
        WorkerLease receiver, ActivationReceiptDto proof, CancellationToken ct)
    {
        var confirmation = await store.AtomicAsync(
            token => store.ConfirmActivationAsync(receiver, proof, token), ct, retryConflict: true);
        if (confirmation?.Completed != null) wakeup.Signal();
        return confirmation;
    }

    internal Task<int[]?> ClaimActivationUploadsAsync(WorkerLease lease, CancellationToken ct) =>
        store.AtomicAsync(token => store.ClaimActivationUploadsAsync(lease, token), ct, retryConflict: true);

    internal Task<bool?> ActivationReadyAsync(WorkerLease lease, CancellationToken ct) =>
        store.ActivationReadyAsync(lease, ct);
}
