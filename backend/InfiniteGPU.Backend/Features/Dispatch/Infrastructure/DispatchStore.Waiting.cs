using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Compute.Planning;
using Microsoft.EntityFrameworkCore;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private sealed record WaitingJob(Guid Id, Guid Leader, string Owner, bool Personal, bool Mixed, decimal Hourly,
        DateTime CreatedAt, TaskState Status, int Members, int PriorAttempts, string Spec, bool Retry, bool Terminal);

    private sealed record Cohort(Guid Task, Guid[] Devices);

    // Only the pre-upgrade torch.save queue needs this projection. Every rank
    // of a decoder shares its leader's sources. Avoid fetching one copy per PC.
    private sealed record ArchivedJob(Guid TaskId, string Spec);
    private static readonly Func<AppDbContext, Guid[], IAsyncEnumerable<ArchivedJob>> ArchiveLeaders =
        EF.CompileAsyncQuery((AppDbContext context, Guid[] ids) =>
            context.Subtasks.TagWith("Dispatch.LegacyArchives").AsNoTracking()
                .Where(s => ids.Contains(s.TaskId) && s.Cooperative && s.ShardIndex == 0 &&
                    s.BatchGroupId == s.TaskId && s.ReplacedById == null)
                .Select(s => new ArchivedJob(s.TaskId, s.ExecutionSpecJson)));

    private async Task FilterLegacyArchivesAsync(List<Candidate> pairs, CancellationToken ct)
    {
        if (!pairs.Any(p => p.LegacyArchive)) return;
        var supported = new HashSet<Guid>();
        foreach (var page in pairs.Where(p => p.LegacyArchive).Select(p => p.TaskId).Distinct().Chunk(WorkerOffers.PageSize))
            await foreach (var job in ArchiveLeaders(db, page).WithCancellation(ct))
                if (LanguageStore.LegacyReaderAccepts(job.Spec)) supported.Add(job.TaskId);
        pairs.RemoveAll(p => p.LegacyArchive && !supported.Contains(p.TaskId));
    }

    // One bounded queue read. No prompt, input file, token, or result is materialized during placement.
    // Retry attempts remain separate immutable rows. Wait out the previous device's exclusion period.
    private static readonly Func<AppDbContext, int, DateTime, bool, bool, bool, DateTime, Guid,
        IAsyncEnumerable<WaitingJob>> Waiting =
        EF.CompileAsyncQuery((AppDbContext context, int take, DateTime retryBefore, bool personalOnly,
            bool scan, bool retry, DateTime created, Guid after) =>
            context.Subtasks.TagWith("Dispatch.WaitingLanguage").AsNoTracking()
                // The personal pass can grant a complete mixed group, but may
                // only replan a mixed request once public PCs are visible too.
                .Where(s => (!personalOnly || s.Task.Personal) && s.Cooperative && s.ShardIndex == 0 &&
                    (scan || s.ExecutionStageId == null) &&
                    (after == Guid.Empty || retry && !s.RequiresReassignment || s.RequiresReassignment == retry &&
                        (s.CreatedAt > created || s.CreatedAt == created && s.Id.CompareTo(after) > 0)) &&
                    s.Status == SubtaskStatus.Pending && s.DeviceId == null && s.BatchGroupId == s.TaskId &&
                    s.Task.PricingJson != null && !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null) &&
                    (s.Task.Status == TaskState.Pending || s.Task.Status == TaskState.InProgress) &&
                    (!s.RequiresReassignment || s.ReassignmentRequestedAtUtc <= retryBefore) &&
                    !s.Task.Subtasks.Any(peer => peer.Cooperative && peer.RequiresReassignment &&
                        peer.ReassignmentRequestedAtUtc > retryBefore) &&
                    s.Task.User.IsActive && (s.Task.Personal || s.Task.User.Balance > 0))
                .OrderByDescending(s => s.RequiresReassignment).ThenBy(s => s.CreatedAt).ThenBy(s => s.Id).Take(take)
                .Select(s => new WaitingJob(s.TaskId, s.Id, s.Task.UserId, s.Task.Personal, s.Task.Mixed,
                    s.Task.ReferenceHourly, s.CreatedAt, s.Task.Status, s.ShardCount, s.PriorAttempts, s.ExecutionSpecJson,
                    s.RequiresReassignment, s.ExecutionStageId != null)));

    // A previous attempt may have fit only after shrinking a chunk or paging weights.
    // Clear the provisional layer keys for that entire cohort so the normal grant search
    // starts from the accepted workload, even when the stale cut still fits its replacement.
    private static void ReplanReplacements(NextJob[] attempts)
    {
        HashSet<Guid>? tasks = null;
        foreach (var (_, job) in attempts)
        {
            if (!job.Cooperative || job.ShardIndex != 0 || job.ExecutionStageId != null ||
                job.BatchGroupId != job.TaskId || string.IsNullOrEmpty(job.ExecutionSpecJson)) continue;
            var spec = JsonSerializer.Deserialize<LanguageSpec>(job.ExecutionSpecJson, LanguageStore.Json);
            if (spec is { RunMode: "language-stage", Deferred.Original: not null })
                (tasks ??= []).Add(job.TaskId);
        }

        if (tasks == null) return;
        foreach (var (_, job) in attempts)
            if (job.Cooperative && tasks.Contains(job.TaskId)) job.OnnxModelBlobUri = null;
    }

    private async Task<Cohort?> RepartitionAsync(Guid[] devices, int limit, DateTime retryBefore, bool personalOnly,
        DispatchWakeup? scan, CancellationToken ct)
    {
        int window = _limits.CandidateWindow;
        var cursor = scan?.LanguagePage;
        var waiting = await DispatchQueries.CollectAsync(Waiting(db, window + 1, retryBefore, personalOnly, scan != null,
            cursor?.Retry ?? false, cursor?.CreatedAt ?? DateTime.MinValue, cursor?.Leader ?? Guid.Empty), ct);
        scan?.ContinueLanguage(null);
        if (waiting.Count == 0) return null;
        // A rotating window may never contain all of a group's capable workers.
        // Only the automatic dispatcher can widen the search. Direct claims and
        // personal-only batches keep their original, explicit device boundary.
        if (scan != null && LiveWorkers.Count > devices.Length) devices = LiveWorkers.Identifiers();
        var selection = new WorkerOffers.Request(WorkerOffers.Engine.WaitingLanguage, "", RunTarget.Network, null, "");
        var snapshot = new List<WorkerOffers.Offer>(devices.Length);
        var since = Now.AddMinutes(-_language.MaxProfileAgeMinutes);
        await foreach (var offer in WorkerOffers.ReadAsync(db, since, [], selection, ct, devices)) snapshot.Add(offer);
        if (snapshot.Count == 0) return null;

        int maximum = Math.Min(_language.MaxWorkers, limit);
        int examined = 0;
        foreach (var row in waiting.Take(window))
        {
            examined++;
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(row.Spec) ||
                JsonSerializer.Deserialize<LanguageSpec>(row.Spec, LanguageStore.Json) is not
                    { RunMode: "language-stage", Job: { } job } spec ||
                job.TaskId != row.Id || job.Layers.Length != row.Members || job.Resume != spec.ResumeFromTaskId.HasValue) continue;
            var shape = job.Model.Config.Shape;
            var eligible = snapshot.Where(d => (!job.Workload.Training || d.LoraTraining) &&
                    d.Eligible(row.Owner, personalOnly || row.Personal, row.Mixed, row.Hourly))
                .OrderByDescending(d => Math.Min(d.ProcessLimit, d.Ram)).ThenBy(d => d.Id);
            if (row.Terminal)
            {
                // The encoder has committed its outputs or a codec is waiting.
                // Preserve this plan and match its ranks across rotation pages.
                if (row.Members > maximum) continue;
                int minimum = DecoderPlacement.MinimumProtocol(shape, job.Workload, job.TensorParallel, job.Model.RequiresZip64Reader);
                var ids = eligible.Where(d => d.ProtocolVersion >= minimum)
                    .Take(Math.Min(_language.OfferLimit, WorkerOffers.PageSize)).Select(d => d.Id).ToArray();
                if (ids.Length < row.Members) continue;
                Continue(row);
                return new(row.Id, ids);
            }
            if (spec.Deferred is not { } pending || pending.RequestedWorkers < 0 ||
                pending.RequestedWorkers > maximum ||
                pending.RequestedWorkers > 0 && pending.RequestedWorkers != row.Members) continue;
            var offers = Language.Domain.WorkerProfile.Window(eligible.Select(d => d.LanguageProfile()), _language.OfferLimit)
                .Select(d => d.ToOffer("", shape.Layers))
                .Where(o => o.MemoryBytes > 0 && o.CacheLimitBytes > 0).ToArray();
            if (offers.Length == 0 || offers.Length < pending.RequestedWorkers) continue;
            var routing = new PlacementOptions(maximum, pending.InputTokens, _language.BandwidthWeight,
                _language.LatencyWeight, routes is { Any: true } ? routes.Find : null, job.SequenceCount,
                _language.PlacementSearchSteps);
            var original = pending.Original ?? job.Workload;
            var fit = DecoderPlacement.Fit(job.Model, original, offers, pending.RequestedWorkers,
                routing, pending.AllowNativeBfloat16, _language, routes is { Any: true } ? routes.Direct : null, ct, pending.Preference);
            if (fit.Placement is not { Stages: var parts }) continue;

            var stages = LanguageStages.Describe(job.Model, fit.Workload, parts, offers);
            var preferred = Language.Domain.WorkerProfile.Preferred(parts);
            var updated = job with { Workload = fit.Workload, Layers = parts.Select(p => p.Layers).ToArray() };
            var hints = pending with { Queued = false, Original = original == fit.Workload ? null : original };
            var members = stages.Select((stage, i) => LanguageStages.Create(updated, stage, preferred[i],
                row.CreatedAt, spec.ResumeFromTaskId, hints)).ToArray();
            await ApplyPlacementAsync(row, members, ct);
            Continue(row);
            return new(row.Id, preferred.Select(id => id!.Value).ToArray());
        }
        Continue(waiting[examined - 1]);
        return null;

        void Continue(WaitingJob last)
        {
            if (examined < waiting.Count)
                scan?.ContinueLanguage(new(last.Retry, last.CreatedAt, last.Leader));
        }
    }
}
