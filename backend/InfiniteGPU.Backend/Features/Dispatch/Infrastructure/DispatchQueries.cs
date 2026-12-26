using System.Linq.Expressions;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Templates.Domain;
using Microsoft.EntityFrameworkCore;
using Hardware = InfiniteGPU.Contracts.Models.HardwareCapabilitiesDto;
using TaskEntity = InfiniteGPU.Backend.Data.Entities.Task;
using TaskState = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

internal sealed record DispatchRow(Subtask Work, TaskEntity Parent, int Siblings, long? GraphBytes)
{
    public Subtask Attach()
    {
        Work.Task = Parent;
        return Work;
    }
}

internal sealed record Expiry(Guid SubtaskId, Guid TaskId, bool Api, int Attempts, bool Terminal, int CooperativeSize, bool Offered = false, Guid? PendingActivationId = null);
internal sealed record CooperativeJob(Guid SubtaskId, Guid TaskId, int Attempts, bool Expired);

/// <summary>Compiled SQL Server reads. Bounded Guid arrays are expanded to scalar SQL parameters by EF 10.</summary>
internal static class DispatchQueries
{
    // The unique open lease of rank zero represents its entire cohort, even while the
    // clients have yet to exchange tickets. The dispatch transaction owns the grant lock.
    internal static readonly Func<AppDbContext, int, CancellationToken, Task<int>> ReservedSessions =
        EF.CompileAsyncQuery((AppDbContext db, int maximum, CancellationToken ct) =>
            db.ExecutionLeases.Where(l => l.ReleasedAtUtc == null && l.Subtask.Cooperative &&
                l.Subtask.ShardIndex == 0).OrderBy(l => l.SubtaskId).Take(maximum).Count());

    // Discover local demand before public jobs or devices can fill the dispatch window.
    // Do not load any task payloads or enumerate public devices.
    internal static readonly Func<AppDbContext, int, IAsyncEnumerable<string>> PersonalOwners =
        EF.CompileAsyncQuery((AppDbContext db, int take) =>
            db.Subtasks.TagWith("Dispatch.PersonalOwners").AsNoTracking()
                .Where(s => s.PendingActivationId == null && (s.Task.Personal || s.Task.Mixed) && s.Task.User.IsActive &&
                    (s.Status == SubtaskStatus.Pending || s.Status == SubtaskStatus.Failed && s.RequiresReassignment) &&
                    (s.Task.Status == TaskState.Pending || s.Task.Status == TaskState.InProgress) &&
                    db.Devices.Any(d => d.ProviderUserId == s.Task.UserId && d.IsConnected))
                .GroupBy(s => s.Task.UserId)
                .OrderBy(g => g.Min(s => s.CreatedAt)).ThenBy(g => g.Key)
                .Select(g => g.Key).Take(take));

    // Reject incompatible jobs before TOP. This matters when an older, oversized model heads the queue.
    internal static readonly Func<AppDbContext, Guid[], Guid, string, DateTime, int, int, int, Guid?, bool, Guid?,
        IAsyncEnumerable<Candidate>> Candidates =
        EF.CompileAsyncQuery((AppDbContext db, Guid[] devices, Guid jobId, string providerId,
            DateTime retryBefore, int window, int maxPairs, int cooperativeLimit, Guid? activationSource, bool personalOnly,
            Guid? cohort) =>
            (from d in db.Devices.AsNoTracking()
             join usage in db.Subtasks
                 .Where(s => s.DeviceId != null && devices.Contains(s.DeviceId.Value) &&
                     (s.Status == SubtaskStatus.Assigned || s.Status == SubtaskStatus.Executing))
                 .GroupBy(s => s.DeviceId)
                 .Select(g => new
                 {
                     Device = g.Key,
                     Active = g.Count(),
                     Ram = g.Sum(s => Math.Ceiling(s.RequiredRamBytes /
                         (s.ResourceSafetyFactor >= 0.50m ? (double)s.ResourceSafetyFactor : 0.50d))),
                     Video = g.Sum(s => Math.Ceiling(s.RequiredVideoMemoryBytes /
                         (s.ResourceSafetyFactor >= 0.50m ? (double)s.ResourceSafetyFactor : 0.50d))),
                     Disk = g.Sum(s => Math.Ceiling(s.RequiredDiskBytes /
                         (s.ResourceSafetyFactor >= 0.50m ? (double)s.ResourceSafetyFactor : 0.50d)))
                 }) on d.Id equals usage.Device into usageGroup
             from used in usageGroup.DefaultIfEmpty()
             let active = (int?)used.Active ?? 0
             let ram = d.AvailableRamBytes - ((long?)used.Ram ?? 0)
             let video = d.AvailableVideoMemoryBytes - ((long?)used.Video ?? 0)
             let disk = d.AvailableDiskBytes - ((long?)used.Disk ?? 0)
             where devices.Contains(d.Id) && d.IsConnected && d.LastConnectionId != null &&
                   d.ProtocolVersion >= 2 && d.CapabilitiesMeasuredAtUtc != null && d.Provider.IsActive &&
                   (providerId == "" || d.ProviderUserId == providerId) && active < d.MaxConcurrentTasks
             from s in db.Subtasks
                 .Where(s => s.PendingActivationId == activationSource && (jobId == Guid.Empty || s.Id == jobId) &&
                     (cohort == null || s.TaskId == cohort && s.Cooperative) &&
                     (!s.Pipeline || !s.ExecutionSpecJson.StartsWith(PipelineSpec.WaitingPrefix)) &&
                     (d.ProtocolVersion >= Hardware.TensorProtocol ||
                         !s.ExecutionSpecJson.StartsWith(OnnxCompilerAdmission.SpecPrefix) &&
                         (!s.Pipeline || !s.ExecutionSpecJson.StartsWith(PipelineSpec.TensorPrefix))) &&
                     (s.Task.UserId == d.ProviderUserId
                         ? s.Task.Personal || s.Task.Mixed
                         : !personalOnly && !s.Task.Personal && !d.PersonalOnly && s.Task.User.Balance > 0 &&
                             (d.MinimumGrossHourly <= 0 || s.Task.ReferenceHourly >= d.MinimumGrossHourly)) &&
                     (!s.Pipeline || d.SupportsPipelines && d.PipelineRuntime == Compute.Hub.PipelineBundle.Runtime &&
                         (d.LanguageMemoryBytes == 0 || s.RequiredRamBytes <= d.LanguageMemoryBytes)) &&
                     // During the retry window reserve healthy stages for their own PC. If that
                     // PC leaves as well, the normal placement fallback can take over later.
                     (!s.Cooperative || s.RequiresReassignment || s.PreferredDeviceId == null ||
                         s.PreferredDeviceId == d.Id || s.LastCommandAtUtc == null || s.LastCommandAtUtc <= retryBefore ||
                         !s.ExecutionLeases.Any()) &&
                     (s.PreviousDeviceId == null || s.PreviousDeviceId != d.Id || s.ReassignmentRequestedAtUtc <= retryBefore) &&
                     // A priced job without a layer cache key has only a placeholder. Run the placement
                     // search against the live cohort before granting any of those ranks.
                     (!s.Cooperative || d.SupportsLanguage && d.ProtocolVersion >= Hardware.NativeDecoderProtocol &&
                         (d.ProtocolVersion >= Hardware.TensorProtocol || s.OnnxModelBlobUri == null ||
                             !s.OnnxModelBlobUri.Contains(LanguageStageDto.TensorMarker)) &&
                         s.ShardCount > 0 && s.ShardCount <= cooperativeLimit &&
                          (s.OnnxModelBlobUri != null || s.Task.PricingJson == null) &&
                          s.RequiredRamBytes <= d.LanguageMemoryBytes && s.RequiredDiskBytes <= d.LanguageCacheBytes &&
                          !d.Subtasks.Any(activeJob => activeJob.Cooperative &&
                              (activeJob.Status == SubtaskStatus.Assigned || activeJob.Status == SubtaskStatus.Executing))) &&
                     (s.Status == SubtaskStatus.Pending || s.Status == SubtaskStatus.Failed && s.RequiresReassignment) &&
                     s.Task.Status != TaskState.Failed && s.Task.Status != TaskState.Completed &&
                     s.Task.User.IsActive &&
                     s.ResourceSafetyFactor >= 0.50m && s.ResourceSafetyFactor <= 0.80m &&
                     // A decimal(4,3) factor otherwise causes EF to cast whole byte counts to decimal(4,3).
                     // MatchPlanner also rechecks the exact decimal budget with concurrent reservations.
                     s.RequiredRamBytes > 0 && s.RequiredRamBytes <= ram * (double)s.ResourceSafetyFactor &&
                     s.RequiredVideoMemoryBytes >= 0 && s.RequiredVideoMemoryBytes <= video * (double)s.ResourceSafetyFactor &&
                     s.RequiredDiskBytes >= 0 && s.RequiredDiskBytes <= disk * (double)s.ResourceSafetyFactor &&
                     ((!s.RequiresGpu && s.RequiredVideoMemoryBytes == 0) ||
                         d.HasGpu && d.ExecutionProvider == "gpu" && video > 0) &&
                     (!s.RequiresNpu || d.HasNpu && (d.ExecutionProvider == "npu" || d.ExecutionProvider == "gpu") &&
                         (s.RequiredComputeTops <= 0 || d.ExecutionProvider == "npu")) &&
                     (s.RequiredNetworkMbps <= 0 || d.NetworkMbps >= s.RequiredNetworkMbps) &&
                     (s.RequiredComputeTops <= 0 || d.ComputeTops >= s.RequiredComputeTops) &&
                     !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null ||
                         l.DeviceId == d.Id && l.ReleasedAtUtc > retryBefore &&
                         !(s.Cooperative && !s.RequiresReassignment && s.PreferredDeviceId == d.Id)))
                 .OrderByDescending(s => s.RequiresReassignment)
                 .ThenBy(s => s.CreatedAt).ThenBy(s => s.Id)
                 .Take(window)
             orderby s.RequiresReassignment descending, s.CreatedAt, s.Id, d.Id
             select new Candidate(d.Id, d.ProviderUserId, d.LastConnectionId!, ram, video, disk,
                 active, d.MaxConcurrentTasks - active, d.ComputeTops ?? 0, d.NetworkMbps ?? 0,
                 d.NetworkLatencyMs ?? double.MaxValue, s.Id, s.TaskId, s.BatchGroupId, s.CreatedAt,
                 // Prefer a previous shard's warm session over a model merely present on disk.
                 s.RequiresReassignment, s.PreferredDeviceId == d.Id ? 2 : s.OnnxModelBlobUri != null &&
                    d.CachedModels.Any(m => m.ModelUrl == s.OnnxModelBlobUri) ? 1 : 0,
                 s.RequiredRamBytes, s.RequiredVideoMemoryBytes, s.RequiredDiskBytes, s.ResourceSafetyFactor,
                 s.Cooperative, s.ShardIndex, s.ShardCount, d.CapabilitiesMeasuredAtUtc!.Value, d.ProtocolVersion))
            .Take(maxPairs));

    // A subtask's own ParametersJson carries the exact worker inputs. Loading the parent collections
    // would copy every other stage's bindings and multiply the number of rows for a task with N inputs.
    internal static readonly Func<AppDbContext, Guid[], IAsyncEnumerable<DispatchRow>> ByIds =
        EF.CompileAsyncQuery((AppDbContext db, Guid[] ids) => db.Subtasks.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .Select(s => new DispatchRow(s, new TaskEntity
            {
                Id = s.TaskId, UserId = s.Task.UserId, Name = s.Task.Name, Type = s.Task.Type, Personal = s.Task.Personal, Mixed = s.Task.Mixed,
                CreatedAt = s.Task.CreatedAt, Status = s.Task.Status, EstimatedCost = s.Task.EstimatedCost,
                RequiresGpu = s.Task.RequiresGpu, RequiresNpu = s.Task.RequiresNpu, ReferenceHourly = s.Task.ReferenceHourly,
                RequiredComputeTops = s.Task.RequiredComputeTops, RequiredNetworkMbps = s.Task.RequiredNetworkMbps,
                FillBindingsViaApi = s.Task.FillBindingsViaApi, CompletionPercent = s.Task.CompletionPercent
            }, s.Task.Subtasks.Count(), s.ExecutionStage == null || s.Pipeline ? null :
                (long?)(s.ExecutionStage.EstimatedPeakMemoryBytes > s.ExecutionStage.ModelSizeBytes * 2 ?
                    s.ExecutionStage.EstimatedPeakMemoryBytes : s.ExecutionStage.ModelSizeBytes * 2))));

    private static readonly Expression<Func<ExecutionLease, LeaseSnapshot>> LeaseFields =
        l => new LeaseSnapshot(l.Subtask.TaskId, l.Subtask.Task.UserId, l.Subtask.Task.Type,
            l.Subtask.Task.FillBindingsViaApi, l.AcquiredAtUtc, l.ReleasedAtUtc, l.ExpiresAtUtc,
            l.Device.ExecutionProvider, l.Device.TotalRamBytes, l.Device.HasGpu, l.Device.HasNpu,
            l.Subtask.ShardCount, l.Subtask.ShardIndex, l.Subtask.ExecutionStageId,
            l.Subtask.ExecutionSpecJson, l.Subtask.Params, l.Subtask.Status, l.Subtask.RowVersion,
            l.Subtask.PriorAttempts + l.Subtask.ExecutionLeases.Count() -
                (l.Subtask.Cooperative ? l.Subtask.TimelineEvents.Count(e => e.EventType == "peer-paused") : 0), l.Subtask.ResultsJson, l.Subtask.Cooperative,
            l.Subtask.BatchGroupId, l.Subtask.RequiresGpu, l.Subtask.RequiresNpu,
            new WorkerLease(l.SubtaskId, l.Id, l.DeviceId,
                l.ProviderUserId, l.Device.LastConnectionId), l.Subtask.Task.PricingJson != null,
            l.Device.TotalVideoMemoryBytes, l.Subtask.ExecutionStage == null ? 0 : l.Subtask.ExecutionStage.ModelSizeBytes,
            l.Subtask.RequiredRamBytes, l.Subtask.RequiredVideoMemoryBytes, l.Subtask.Pipeline,
            l.Subtask.ExecutionStage != null && !l.Subtask.ExecutionStage.IsTerminal,
            l.Subtask.PendingActivationId, l.Subtask.ActivationOfferJson, l.Subtask.Task.Mixed);

    internal static readonly Func<AppDbContext, Guid, Guid, Guid, string, string?, CancellationToken,
        Task<LeaseSnapshot?>> Lease =
        EF.CompileAsyncQuery((AppDbContext db, Guid leaseId, Guid jobId, Guid deviceId, string providerId,
            string? connection, CancellationToken ct) => db.ExecutionLeases.AsNoTracking()
            .Where(l => l.Id == leaseId && l.SubtaskId == jobId && l.DeviceId == deviceId &&
                l.ProviderUserId == providerId && l.Device.ProviderUserId == providerId &&
                l.Device.IsConnected && l.Device.Provider.IsActive &&
                (connection == null || l.Device.LastConnectionId == connection) &&
                l.Subtask.AssignedProviderId == providerId && l.Subtask.DeviceId == deviceId &&
                (l.Subtask.Status != SubtaskStatus.Completed || l.ReleasedAtUtc == l.Subtask.CompletedAt) &&
                (l.Subtask.Task.Mixed || l.Subtask.Task.Personal == (l.Subtask.Task.UserId == providerId)) && l.Subtask.Task.User.IsActive)
            .Select(LeaseFields)
            .SingleOrDefault());

    // Only the broker can report a lost socket after SignalR has already marked the PC offline.
    // Bind to the exact unreleased grant. Ordinary worker commands still require a live connection.
    internal static readonly Func<AppDbContext, Guid, Guid, Guid, string, CancellationToken,
        Task<LeaseSnapshot?>> RoomLease =
        EF.CompileAsyncQuery((AppDbContext db, Guid leaseId, Guid jobId, Guid deviceId, string providerId,
            CancellationToken ct) => db.ExecutionLeases.AsNoTracking()
            .Where(l => l.Id == leaseId && l.SubtaskId == jobId && l.DeviceId == deviceId &&
                l.ProviderUserId == providerId && l.ReleasedAtUtc == null && l.Subtask.Cooperative &&
                l.Subtask.AssignedProviderId == providerId && l.Subtask.DeviceId == deviceId &&
                l.Subtask.Task.Status == TaskState.InProgress)
            .Select(LeaseFields).SingleOrDefault());

    internal static readonly Func<AppDbContext, Guid[], IAsyncEnumerable<LeaseSnapshot>> Group =
        EF.CompileAsyncQuery((AppDbContext db, Guid[] ids) => db.ExecutionLeases.AsNoTracking()
            .Where(l => ids.Contains(l.Id) && l.Subtask.Cooperative && l.Device.IsConnected &&
                l.Device.SupportsLanguage && l.Device.ProtocolVersion >= Hardware.NativeDecoderProtocol &&
                (l.Device.ProtocolVersion >= Hardware.TensorProtocol || l.Subtask.OnnxModelBlobUri == null ||
                    !l.Subtask.OnnxModelBlobUri.Contains(LanguageStageDto.TensorMarker)) &&
                l.Device.LastConnectionId != null && l.Device.Provider.IsActive &&
                l.Device.ProviderUserId == l.ProviderUserId && l.Subtask.DeviceId == l.DeviceId &&
                l.Subtask.AssignedProviderId == l.ProviderUserId &&
                (l.Subtask.Status != SubtaskStatus.Completed || l.ReleasedAtUtc == l.Subtask.CompletedAt) &&
                (l.Subtask.Task.Mixed || l.Subtask.Task.Personal == (l.Subtask.Task.UserId == l.ProviderUserId)) && l.Subtask.Task.User.IsActive)
            .Select(LeaseFields));

    internal static readonly Func<AppDbContext, Guid, CancellationToken, Task<bool>> HasIncomplete =
        EF.CompileAsyncQuery((AppDbContext db, Guid taskId, CancellationToken ct) =>
            db.Subtasks.Any(s => s.TaskId == taskId && s.Status != SubtaskStatus.Completed));

    internal static readonly Func<AppDbContext, Guid, string, Guid, CancellationToken, Task<Subtask?>> Heartbeat =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, string providerId, Guid deviceId, CancellationToken ct) =>
            db.Subtasks.AsNoTracking().Where(s => s.Id == id && s.AssignedProviderId == providerId &&
                    s.DeviceId == deviceId && s.Task.User.IsActive &&
                    s.Task.Status != TaskState.Failed && s.Task.Status != TaskState.Completed &&
                    (s.Status == SubtaskStatus.Assigned || s.Status == SubtaskStatus.Executing))
                .Select(s => new Subtask
                {
                    Id = s.Id, TaskId = s.TaskId, DeviceId = s.DeviceId, AssignedProviderId = s.AssignedProviderId,
                    Status = s.Status, Progress = s.Progress, StartedAt = s.StartedAt,
                    CreatedAt = s.CreatedAt, AssignedAt = s.AssignedAt, RowVersion = s.RowVersion,
                    ExecutionStateJson = s.ExecutionStateJson,
                    Task = new TaskEntity { Id = s.TaskId, Type = s.Task.Type, UserId = s.Task.UserId }
                }).SingleOrDefault());

    internal static readonly Func<AppDbContext, Guid, Guid, Guid, CancellationToken, Task<bool>> HasPlan =
        EF.CompileAsyncQuery((AppDbContext db, Guid taskId, Guid compilerId, Guid leaseId, CancellationToken ct) =>
            db.ExecutionPlans.Any(p => p.TaskId == taskId && p.Id == compilerId &&
                p.CompilerLeaseId == leaseId &&
                p.Status == ExecutionPlanStatus.Ready && p.Stages.Any()));

    internal static readonly Func<AppDbContext, Guid, string, CancellationToken, Task<bool>> CanObserve =
        EF.CompileAsyncQuery((AppDbContext db, Guid taskId, string userId, CancellationToken ct) =>
            db.Tasks.Any(t => t.Id == taskId && t.UserId == userId && t.User.IsActive));

    internal static readonly Func<AppDbContext, DateTime, int, IAsyncEnumerable<Expiry>> Expired =
        EF.CompileAsyncQuery((AppDbContext db, DateTime now, int take) => db.Subtasks.AsNoTracking()
            .Where(s => (s.Status == SubtaskStatus.Assigned || s.Status == SubtaskStatus.Executing) &&
                (s.NextHeartbeatDueAtUtc == null || s.NextHeartbeatDueAtUtc <= now) &&
                !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null && l.ExpiresAtUtc > now))
            .OrderBy(s => s.NextHeartbeatDueAtUtc).ThenBy(s => s.Id)
            .Take(take)
            .Select(s => new Expiry(s.Id, s.TaskId, s.Task.FillBindingsViaApi, s.PriorAttempts + s.ExecutionLeases.Count() -
                (s.Cooperative ? s.TimelineEvents.Count(e => e.EventType == "peer-paused") : 0),
                s.Task.Status == TaskState.Completed || s.Task.Status == TaskState.Failed,
                s.Cooperative ? s.ShardCount : 0, s.ActivationOfferJson != null, s.PendingActivationId)));

    internal static readonly Func<AppDbContext, Guid[], DateTime, int, IAsyncEnumerable<CooperativeJob>> GroupJobs =
        EF.CompileAsyncQuery((AppDbContext db, Guid[] tasks, DateTime now, int take) => db.Subtasks.AsNoTracking()
            .Where(s => tasks.Contains(s.TaskId) && s.Cooperative &&
                (s.Status == SubtaskStatus.Assigned || s.Status == SubtaskStatus.Executing))
            .OrderBy(s => s.TaskId).ThenBy(s => s.ShardIndex)
            .Take(take)
            .Select(s => new CooperativeJob(s.Id, s.TaskId, s.PriorAttempts + s.ExecutionLeases.Count() -
                (s.Cooperative ? s.TimelineEvents.Count(e => e.EventType == "peer-paused") : 0),
                (s.NextHeartbeatDueAtUtc == null || s.NextHeartbeatDueAtUtc <= now) &&
                !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null && l.ExpiresAtUtc > now))));

    internal static async Task<List<T>> CollectAsync<T>(IAsyncEnumerable<T> rows, CancellationToken ct)
    {
        var items = new List<T>();
        await foreach (var row in rows.WithCancellation(ct)) items.Add(row);
        return items;
    }
}
