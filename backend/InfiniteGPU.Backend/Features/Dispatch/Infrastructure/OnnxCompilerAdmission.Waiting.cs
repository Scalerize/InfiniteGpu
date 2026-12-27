using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using Microsoft.EntityFrameworkCore;
using Job = InfiniteGPU.Backend.Data.Entities.Task;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

internal static partial class OnnxCompilerAdmission
{
    // Informational to a direct worker, including v3. Only the server can issue
    // this marker, and only on a fresh automatic run of a self-contained graph.
    internal const string DeferredPrefix = "{\"deferredOnnx\":{";

    internal static string? DeferredSpec(Job job, PartitioningOptionsDto? options, long inputs, int examples,
        InferenceOptions limits, bool automaticBatches = false, KernelProfileDto? kernelProfile = null)
    {
        if (job.Type != TaskType.Inference || job.FillBindingsViaApi || job.OnnxModelBlobUri == null ||
            options != null || inputs < 0 || examples < 1 || examples > Math.Min(limits.MaxItems, limits.MaxStageRuns))
            return null;
        var spec = new InferenceSpec("inference", job.OnnxModelBlobUri, TaskType.Inference)
        {
            KernelProfile = kernelProfile,
            DeferredOnnx = new(inputs, examples) { AutomaticBatches = automaticBatches && examples == 1 }
        };
        return JsonSerializer.Serialize(spec, InferenceRequest.Json);
    }

    // No model, prompt or input payload is materialized to reconsider a queued run.
    private static readonly Func<AppDbContext, Guid, string, CancellationToken, Task<Job?>> PendingOnnx =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, string spec, CancellationToken ct) =>
            db.Tasks.TagWith("Dispatch.PendingOnnx").AsNoTracking()
                .Where(t => t.Id == id && t.Status == TaskState.Pending && t.Type == TaskType.Inference &&
                    !t.FillBindingsViaApi && t.PricingJson != null &&
                    t.Subtasks.Any(s => s.ShardIndex == 0 && s.ExecutionSpecJson == spec))
                .Select(t => new Job
                {
                    Id = t.Id, UserId = t.UserId, Personal = t.Personal, Mixed = t.Mixed, Type = t.Type,
                    OnnxModelBlobUri = t.OnnxModelBlobUri, ReferenceHourly = t.ReferenceHourly,
                    RequiredRamBytes = t.RequiredRamBytes, RequiredDiskBytes = t.RequiredDiskBytes,
                    RequiredVideoMemoryBytes = t.RequiredVideoMemoryBytes, RequiredComputeTops = t.RequiredComputeTops,
                    RequiredNetworkMbps = t.RequiredNetworkMbps, RequiresGpu = t.RequiresGpu, RequiresNpu = t.RequiresNpu,
                    ResourceSafetyFactor = t.ResourceSafetyFactor, RowVersion = t.RowVersion
                }).SingleOrDefault());

    internal static async Task<bool> TryReplanAsync(AppDbContext db, Guid id, string spec, DateTime now,
        DispatchOptions dispatch, InferenceOptions limits, CancellationToken ct)
    {
        if (!spec.StartsWith(DeferredPrefix, StringComparison.Ordinal)) return false;
        InferenceSpec? request;
        try { request = JsonSerializer.Deserialize<InferenceSpec>(spec, InferenceRequest.Json); }
        catch (JsonException) { return false; }
        if (request is not { RunMode: "inference", TaskType: TaskType.Inference, Partitioning: null,
            Compilation: null, DeferredOnnx: { } pending }) return false;
        var job = await PendingOnnx(db, id, spec, ct);
        if (job == null || request.KernelProfile?.IsValid() == false ||
            spec != DeferredSpec(job, null, pending.InputBytes, pending.Examples, limits,
                pending.AutomaticBatches, request.KernelProfile))
            return false;
        var target = job.Personal ? RunTarget.Personal : job.Mixed ? RunTarget.Mixed : RunTarget.Network;
        var compiler = await SelectAsync(db, job, target, job.ReferenceHourly, now, null,
            pending.InputBytes, pending.Examples, dispatch, limits, ct, null, pending.AutomaticBatches, request.KernelProfile);
        if (compiler == null) return false;

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            if (!await DispatchStore.TryLockGrantAsync(db, token)) return false;
            // Serialize with the ordinary grant search. Each compiler is the
            // root of its own plan, keeping the original public item and index.
            int converted = await db.Database.ExecuteSqlAsync($"""
                UPDATE s
                SET [ExecutionSpecJson] = {compiler.Spec}, [BatchGroupId] = NULL,
                    [RequiredRamBytes] = {compiler.RamBytes}, [RequiredComputeTops] = 0,
                    [RequiredVideoMemoryBytes] = 0, [RequiresGpu] = 0, [RequiresNpu] = 0
                FROM [Subtasks] s
                JOIN [Tasks] t WITH (UPDLOCK,HOLDLOCK) ON t.[Id] = s.[TaskId]
                WHERE t.[Id] = {id} AND t.[Status] = {(int)TaskState.Pending} AND t.[Type] = {(int)TaskType.Inference}
                    AND t.[FillBindingsViaApi] = 0 AND t.[PricingJson] IS NOT NULL
                    AND t.[RowVersion] = {job.RowVersion}
                    AND s.[OnnxModelBlobUri] = t.[OnnxModelBlobUri] AND s.[ExecutionSpecJson] = {spec}
                    AND s.[Status] = {(int)SubtaskStatus.Pending} AND s.[ExecutionStageId] IS NULL
                    AND s.[Pipeline] = 0 AND s.[Cooperative] = 0 AND s.[PriorAttempts] = 0
                    AND s.[ReplacedById] IS NULL AND s.[RequiresReassignment] = 0
                    AND s.[ProviderUserId] IS NULL AND s.[DeviceId] IS NULL AND s.[AssignedAt] IS NULL
                    AND s.[ShardCount] = {pending.Examples} AND s.[ShardIndex] >= 0 AND s.[ShardIndex] < {pending.Examples}
                    AND (SELECT COUNT(*) FROM [Subtasks] x WITH (UPDLOCK,HOLDLOCK)
                         WHERE x.[TaskId] = t.[Id]) = {pending.Examples}
                    AND NOT EXISTS (SELECT 1 FROM [ExecutionLeases] l WITH (UPDLOCK,HOLDLOCK)
                                    WHERE l.[SubtaskId] = s.[Id]);
                """, token);
            if (converted != pending.Examples)
            {
                await tx.RollbackAsync(token);
                return false;
            }
            await tx.CommitAsync(token);
            return true;
        }, ct);
    }
}
