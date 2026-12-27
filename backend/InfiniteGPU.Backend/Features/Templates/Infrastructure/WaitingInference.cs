using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Compute.Hub;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

/// <summary>Reconsider an untouched single-stage run after the fleet changes. The
/// original inputs, price, task items and idempotency keys remain authoritative.</summary>
internal sealed partial class WaitingInference(AppDbContext db, TimeProvider time, IModelCatalogReader catalog,
    IPipelineCapacityReader capacity, IOptions<DispatchOptions> dispatch, IOptions<InferenceOptions> limits,
    ModelInspector? inspector = null)
    : IWaitingInference
{
    private sealed record Entry(Guid Id, Guid Task, string Owner, bool Personal, bool Mixed, decimal Hourly,
        DateTime CreatedAt, int Count, string Spec, long Memory, long Disk, byte[] Version);

    // Keyset cursor. An impossible first item must not starve later ones. Keep
    // both formats on one bounded query, without reading the input parameter blobs.
    private static readonly Func<AppDbContext, Guid, CancellationToken, Task<Entry?>> Pending =
        EF.CompileAsyncQuery((AppDbContext context, Guid after, CancellationToken ct) =>
            context.Subtasks.TagWith("Dispatch.WaitingInference").AsNoTracking()
                .Where(s => s.Id.CompareTo(after) > 0 && s.ShardIndex == 0 && s.ExecutionStageId == null &&
                    !s.Cooperative && s.Status == SubtaskStatus.Pending && s.DeviceId == null && s.PriorAttempts == 0 &&
                    !s.RequiresReassignment && s.ReplacedById == null && s.Task.Status == TaskState.Pending &&
                    s.Task.Type == TaskType.Inference && s.Task.PricingJson != null &&
                    s.Task.User.IsActive && (s.Task.Personal || s.Task.User.Balance > 0) &&
                    (s.Pipeline && (s.ExecutionSpecJson.StartsWith(WaitingPipelineSpec.Prefix) ||
                        s.ExecutionSpecJson.StartsWith(PipelineSpec.WaitingPrefix)) ||
                    !s.Pipeline && s.ExecutionSpecJson.StartsWith(OnnxCompilerAdmission.DeferredPrefix)) &&
                    !s.ExecutionLeases.Any())
                .OrderBy(s => s.Id)
                .Select(s => new Entry(s.Id, s.TaskId, s.Task.UserId, s.Task.Personal, s.Task.Mixed,
                    s.Task.ReferenceHourly, s.CreatedAt, s.ShardCount, s.ExecutionSpecJson,
                    s.RequiredRamBytes, s.RequiredDiskBytes, s.Task.RowVersion)).FirstOrDefault());

    public async Task<(Guid Next, bool Changed)> RefitAsync(Guid after, CancellationToken ct)
    {
        var row = await Pending(db, after, ct);
        if (row == null) return (Guid.Empty, false);
        try
        {
            bool changed = row.Spec.StartsWith(OnnxCompilerAdmission.DeferredPrefix, StringComparison.Ordinal)
                ? await OnnxCompilerAdmission.TryReplanAsync(db, row.Task, row.Spec, time.GetUtcNow().UtcDateTime,
                    dispatch.Value, limits.Value, ct)
                : await RefitPipelineAsync(row, ct);
            return (row.Id, changed);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is AdmissionException or InvalidDataException or
            HttpRequestException or TimeoutException or JsonException or OperationCanceledException or
            NotSupportedException or ArgumentException or OverflowException)
        {
            // Metadata unavailable, or no possible cut at the current capacity.
            return (row.Id, false);
        }
    }

    private async Task<bool> RefitPipelineAsync(Entry row, CancellationToken ct)
    {
        if (JsonSerializer.Deserialize<WaitingPipelineSpec>(row.Spec, JsonSerializerOptions.Web) is not
            { DeferredPipeline: { } saved, Pipeline: { } job } original) return false;
        var target = row.Personal ? RunTarget.Personal : row.Mixed ? RunTarget.Mixed : RunTarget.Network;
        string uri = Compute.Hub.ComponentSelection.Uri(job.Model, job.Revision, job.ComponentPins, job.Adapter);
        var snapshot = await capacity.ReadAsync(row.Owner, target, row.Hourly, uri, ct,
            job.Runtime == Compute.Hub.PipelineBundle.ComponentRuntime);
        var devices = snapshot.Devices(row.Hourly);
        if (devices.Length == 0) return false;
        bool fits = !original.AwaitingCapacity && devices.Any(d => d.MemoryBytes >= row.Memory && d.DiskBytes >= row.Disk);
        // The aggregate size can rule out a large archive. It cannot prove
        // that any individual file uses the widened reader.
        if (fits && (job.Runtime != PipelineBundle.Runtime || job.ModelBytes <= uint.MaxValue)) return false;
        var bundle = (await catalog.ReadSelectedAsync(job.Model, job.Revision, job.ComponentPins, ct, job.Adapter))
            .ForSavedOperation(job.Pipeline, job.Revision, job.Runtime);
        if (bundle.CacheKey != uri) return false;
        if (job.Runtime == PipelineBundle.Runtime && PipelineFile.RequiresZip64Reader(bundle.Files) &&
            bundle.SupportsAssignment(job.Pipeline, PipelineBundle.ComponentRuntime))
            return await UpgradeReaderAsync(row, uri, ct);
        if (fits || !bundle.SupportsAssignment(job.Pipeline, job.Runtime)) return false;
        PipelineSchedule? RefitStages()
        {
            if (saved.Guidance != GuidancePreference.Serial)
            {
                var direct = snapshot.GuidanceWindow(devices, row.Hourly, 0);
                if (!ReferenceEquals(direct, devices))
                {
                    try { return PipelineSchedule.Refit(original, bundle, direct, row.Count); }
                    catch (Exception error) when (saved.Guidance == GuidancePreference.PreferPair &&
                        error is AdmissionException or InvalidOperationException) { }
                }
            }
            try { return PipelineSchedule.Refit(original, bundle, devices, row.Count); }
            catch (InvalidOperationException)
            {
                var modern = snapshot.Devices(row.Hourly, modern: true);
                if (modern.Length <= devices.Count(d => d.SupportsTensorSections)) return null;
                try { return PipelineSchedule.Refit(original, bundle, modern, row.Count); }
                catch (InvalidOperationException) { return null; }
            }
        }
        var schedule = saved.Media == null ? RefitStages() :
            await RefitMediaAsync(row, original, target, snapshot, bundle, ct);
        if (schedule == null) return false;
        long fixedDisk = checked(saved.Sizes.MaxBinaryBytes + PipelineSchedule.ScratchDisk(saved.Policy));
        long disk = checked(fixedDisk + schedule.Stages.Max(s => s.DownloadBytes));
        if (!original.AwaitingCapacity && !schedule.Distributed && schedule.PeakBytes >= row.Memory && disk >= row.Disk)
            return false;
        var revised = job with
        {
            Inputs = ModelRunWriter.EncoderInputs(schedule, job.Inputs),
            Limits = schedule.ExecutionLimits, ExtendedStreaming = schedule.ExtendedStreaming
        };
        var spec = new PipelineSpec("pipeline", revised, schedule.Preferences)
            { TensorSections = schedule.RequiresTensorProtocol };
        // A single, ordinary stage remains provisional until it receives its
        // first lease. The chosen PC can disappear between planning and grant.
        string? pending = !schedule.Distributed && !spec.TensorSections
            ? JsonSerializer.Serialize(new WaitingPipelineSpec(saved, revised, schedule.Preferences), JsonSerializerOptions.Web)
            : null;
        int outputs = schedule.Assembly == null ? row.Count : saved.AssemblyItems;
        return await ReplaceAsync(row, uri, schedule, spec, pending, disk, fixedDisk, outputs, ct);
    }

    // Both refits and runtime upgrades are fenced by the same snapshot. No
    // metadata lookup happens while holding the grant or parent lock.
    private async Task<bool> LockPendingAsync(Entry row, string uri, long? memory, long? disk, CancellationToken ct)
    {
        if (!await DispatchStore.TryLockGrantAsync(db, ct)) return false;
        int locked = await db.Tasks.Where(t => t.Id == row.Task && t.Status == TaskState.Pending &&
                t.RowVersion == row.Version && t.OnnxModelBlobUri == uri &&
                t.Subtasks.Count == row.Count && t.Subtasks.Any(s => s.Id == row.Id && s.ExecutionSpecJson == row.Spec) &&
                !t.Subtasks.Any(s => !s.Pipeline || s.Cooperative || s.Status != SubtaskStatus.Pending ||
                    s.DeviceId != null || s.ExecutionStageId != null || s.BatchGroupId != null ||
                    s.PriorAttempts != 0 || s.RequiresReassignment || s.ExecutionLeases.Any()))
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => t.RequiredRamBytes, t => memory ?? t.RequiredRamBytes)
                .SetProperty(t => t.RequiredDiskBytes, t => disk ?? t.RequiredDiskBytes), ct);
        return locked == 1;
    }

    // The existing cut may still fit. Upgrade just the pinned reader, including
    // every sibling, before reconsidering the schedule with V5-only offers.
    private Task<bool> UpgradeReaderAsync(Entry row, string uri, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            if (!await LockPendingAsync(row, uri, null, null, token)) return false;
            int changed = await db.Database.ExecuteSqlAsync($"""
                UPDATE [Subtasks]
                SET [ExecutionSpecJson] = JSON_MODIFY([ExecutionSpecJson], 'strict $.pipeline.runtime', {PipelineBundle.ComponentRuntime}),
                    [Params] = JSON_MODIFY([Params], 'strict $.pipeline.runtime', {PipelineBundle.ComponentRuntime})
                WHERE [TaskId] = {row.Task} AND [Status] = {(int)SubtaskStatus.Pending}
                    AND [DeviceId] IS NULL AND [Pipeline] = 1 AND [ExecutionStageId] IS NULL
                    AND [ShardCount] = {row.Count}
                    AND JSON_VALUE([ExecutionSpecJson], '$.pipeline.runtime') = {PipelineBundle.Runtime}
                    AND JSON_VALUE([Params], '$.pipeline.runtime') = {PipelineBundle.Runtime}
                """, token);
            if (changed != row.Count) return false;
            await tx.CommitAsync(token);
            return true;
        }, ct);

    private async Task<bool> ReplaceAsync(Entry row, string uri, PipelineSchedule schedule,
        PipelineSpec spec, string? pending, long disk, long fixedDisk, int outputs, CancellationToken ct)
    {
        var first = schedule.Stages[0];
        string descriptor = JsonSerializer.Serialize(spec, JsonSerializerOptions.Web);
        string job = JsonSerializer.Serialize(spec.Pipeline, JsonSerializerOptions.Web);
        string? partition = schedule.Distributed ? JsonSerializer.Serialize(
            new PipelinePartition(schedule.Stages, MaxWindows: schedule.MaxWindows), JsonSerializerOptions.Web) : null;
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(token);
            if (!await LockPendingAsync(row, uri, schedule.PeakBytes, disk, token)) return false;
            Guid? planId = null, stageId = null;
            if (schedule.Distributed)
            {
                var plan = ModelRunWriter.BuildPlan(row.Task, row.CreatedAt, uri, schedule, spec.Pipeline, row.Count);
                var predictors = schedule.Decoder?.PredictsCodes == true
                    ? ModelRunWriter.CodePredictors(plan, schedule, spec, row.CreatedAt) : null;
                planId = plan.Id;
                stageId = plan.Stages.First().Id;
                db.ExecutionPlans.Add(plan);
                await db.SaveChangesAsync(token);
                int detached = await db.TaskItems.Where(i => i.TaskId == row.Task && i.ResultSubtaskId != null)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.ResultSubtaskId, (Guid?)null), token);
                if (detached != outputs) return false;
                if (predictors != null)
                {
                    if (!await DispatchStore.ConvertPredictorsAsync(db, row.Task, row.Id, row.Count, predictors, token))
                        return false;
                    await tx.CommitAsync(token);
                    return true;
                }
            }
            // Preserve each row's exact input JSON in SQL. One parameterized statement
            // replaces the execution envelope for the entire batch.
            long firstDisk = checked(fixedDisk + first.DownloadBytes);
            long workspace = schedule.Distributed ? 0 : first.MatrixWorkspaceBytes;
            long stream = schedule.Distributed ? 0 : first.StreamFromBytes;
            string? prompt = schedule.Decoder?.PromptField;
            int changed = await db.Database.ExecuteSqlAsync($"""
                UPDATE [Subtasks]
                SET [RequiredRamBytes] = {first.MemoryBytes}, [RequiredDiskBytes] = {firstDisk},
                    [PreferredDeviceId] = {spec.Preferred(0)}, [ExecutionStageId] = {stageId},
                    [BatchGroupId] = {planId},
                    [ExecutionSpecJson] = CASE WHEN [ShardIndex] = 0 THEN {pending ?? descriptor} ELSE {descriptor} END,
                    [Params] = JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(
                        CASE {prompt}
                            WHEN 'language' THEN JSON_MODIFY([Params], '$.inputs.language', NULL)
                            WHEN 'prompt' THEN JSON_MODIFY([Params], '$.inputs.prompt', NULL)
                            ELSE [Params] END,
                        '$.pipeline', JSON_QUERY({job})), '$.partition', JSON_QUERY({partition})),
                        '$.matrixWorkspaceBytes', {workspace}), '$.streamFromBytes', {stream})
                WHERE [TaskId] = {row.Task} AND [Status] = {(int)SubtaskStatus.Pending}
                    AND [DeviceId] IS NULL AND [Pipeline] = 1 AND [ExecutionStageId] IS NULL
                    AND [ShardCount] = {row.Count}
                """, token);
            if (changed != row.Count) return false;
            if (schedule.Decoder?.TextOnly is { } textOnly &&
                !await SkipTextEncodersAsync(row.Task, stageId!.Value, textOnly, token)) return false;
            await tx.CommitAsync(token);
            return true;
        }, ct);
    }
}
