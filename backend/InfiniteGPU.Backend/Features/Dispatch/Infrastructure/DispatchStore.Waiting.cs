using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Compute.Planning;
using Microsoft.EntityFrameworkCore;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    private sealed record WaitingJob(Guid Id, Guid Leader, string Owner, bool Personal, bool Mixed, decimal Hourly,
        DateTime CreatedAt, TaskState Status, int Members, int PriorAttempts, string Spec);

    // One bounded queue read. No prompt, input file, token, or result is materialized during placement.
    // Retry attempts remain separate immutable rows. Wait out the previous device's exclusion period.
    private static readonly Func<AppDbContext, int, DateTime, bool, IAsyncEnumerable<WaitingJob>> Waiting =
        EF.CompileAsyncQuery((AppDbContext context, int take, DateTime retryBefore, bool personalOnly) =>
            context.Subtasks.TagWith("Dispatch.WaitingLanguage").AsNoTracking()
                .Where(s => (!personalOnly || s.Task.Personal || s.Task.Mixed) && s.Cooperative && s.ShardIndex == 0 && s.ExecutionStageId == null &&
                    s.Status == SubtaskStatus.Pending && s.DeviceId == null && s.BatchGroupId == s.TaskId &&
                    s.Task.PricingJson != null && !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null) &&
                    (s.Task.Status == TaskState.Pending || s.Task.Status == TaskState.InProgress) &&
                    (!s.RequiresReassignment || s.ReassignmentRequestedAtUtc <= retryBefore) &&
                    !s.Task.Subtasks.Any(peer => peer.Cooperative && peer.RequiresReassignment &&
                        peer.ReassignmentRequestedAtUtc > retryBefore) &&
                    s.Task.User.IsActive && (s.Task.Personal || s.Task.User.Balance > 0))
                .OrderByDescending(s => s.RequiresReassignment).ThenBy(s => s.CreatedAt).ThenBy(s => s.Id).Take(take)
                .Select(s => new WaitingJob(s.TaskId, s.Id, s.Task.UserId, s.Task.Personal, s.Task.Mixed,
                    s.Task.ReferenceHourly, s.CreatedAt, s.Task.Status, s.ShardCount, s.PriorAttempts, s.ExecutionSpecJson)));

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

    private async Task<Guid?> RepartitionAsync(Guid[] devices, int limit, DateTime retryBefore, bool personalOnly, CancellationToken ct)
    {
        var waiting = await DispatchQueries.CollectAsync(Waiting(db, _limits.CandidateWindow, retryBefore, personalOnly), ct);
        if (waiting.Count == 0) return null;
        var selection = new WorkerOffers.Request(WorkerOffers.Engine.WaitingLanguage, "", RunTarget.Network, null, "");
        var snapshot = new List<WorkerOffers.Offer>(devices.Length);
        var since = Now.AddMinutes(-_language.MaxProfileAgeMinutes);
        await foreach (var offer in WorkerOffers.ReadAsync(db, since, [], selection, ct, devices)) snapshot.Add(offer);
        if (snapshot.Count == 0) return null;

        int maximum = Math.Min(_language.MaxWorkers, limit);
        foreach (var row in waiting)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(row.Spec) ||
                JsonSerializer.Deserialize<LanguageSpec>(row.Spec, LanguageStore.Json) is not
                    { RunMode: "language-stage", Deferred: { } pending, Job: { } job } spec ||
                job.TaskId != row.Id || job.Layers.Length != row.Members || job.Resume != spec.ResumeFromTaskId.HasValue ||
                pending.RequestedWorkers < 0 || pending.RequestedWorkers > maximum ||
                pending.RequestedWorkers > 0 && pending.RequestedWorkers != row.Members) continue;
            var shape = job.Model.Config.Shape;
            var offers = snapshot.Where(d => d.Eligible(row.Owner, personalOnly || row.Personal, row.Mixed, row.Hourly))
                .OrderByDescending(d => Math.Min(d.ProcessLimit, d.Ram)).ThenBy(d => d.Id)
                .Take(_language.OfferLimit)
                .Select(d => d.LanguageProfile().ToOffer("", shape.Layers))
                .Where(o => o.MemoryBytes > 0 && o.CacheLimitBytes > 0).ToArray();
            if (offers.Length == 0 || offers.Length < pending.RequestedWorkers) continue;
            var routing = new PlacementOptions(maximum, pending.InputTokens, _language.BandwidthWeight,
                _language.LatencyWeight, routes is { Any: true } ? routes.Find : null, job.SequenceCount,
                _language.PlacementSearchSteps);
            var original = pending.Original ?? job.Workload;
            var fit = DecoderPlacement.Fit(job.Model, original, offers, pending.RequestedWorkers,
                routing, pending.AllowNativeBfloat16, _language, routes is { Any: true } ? routes.Direct : null, ct);
            if (fit.Placement is not { Stages: var parts }) continue;

            var stages = LanguageStages.Describe(job.Model, fit.Workload, parts, offers);
            var preferred = Language.Domain.WorkerProfile.Preferred(parts);
            var updated = job with { Workload = fit.Workload, Layers = parts.Select(p => p.Layers).ToArray() };
            var hints = pending with { Queued = false, Original = original == fit.Workload ? null : original };
            var members = stages.Select((stage, i) => LanguageStages.Create(updated, stage, preferred[i],
                row.CreatedAt, spec.ResumeFromTaskId, hints)).ToArray();
            await ApplyPlacementAsync(row, members, ct);
            return row.Id;
        }
        return null;
    }
}
