using System.Linq.Expressions;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.ExecutionPlans.Domain;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Templates.Domain;
using InfiniteGPU.Backend.Features.Training.Domain;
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

internal sealed record Expiry(Guid SubtaskId, Guid TaskId, bool Api, int Attempts, bool Terminal, int CooperativeSize, bool Offered = false, Guid? PendingActivationId = null, bool Guidance = false)
{
    internal bool UpgradeCompiler { get; init; }
}
internal sealed record CooperativeJob(Guid SubtaskId, Guid TaskId, int Attempts, bool Expired);

/// <summary>Compiled SQL Server reads. Bounded Guid arrays are expanded to scalar SQL parameters by EF 10.</summary>
internal static class DispatchQueries
{
    // A provisional prediction with a receipt has released its lease. It
    // remains visible until settlement, without consuming its PC's next slot.
    internal static readonly Expression<Func<Subtask, bool>> OccupiesWorker = s =>
        (s.Status == SubtaskStatus.Assigned || s.Status == SubtaskStatus.Executing) &&
        (s.PendingActivationId == null || !s.Pipeline || s.MeterJson == null);

    // A reconnect may lower the negotiated protocol while a grant is still live.
    // Recheck the same graph markers for reads, receipts and renewals.
    internal static readonly Expression<Func<ExecutionLease, bool>> SupportsGraph = l =>
        (l.Device.ProtocolVersion < Hardware.ProfileProtocol ||
            l.Device.HardwareCapabilitiesJson != null &&
            (l.Subtask.Cooperative
                ? l.Device.SupportsLanguage && (l.Subtask.Task.Type != TaskType.Train ||
                    l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.Lora))
                : l.Subtask.Pipeline
                    ? l.Device.SupportsPipelines && l.Device.PipelineRuntime == Compute.Hub.PipelineBundle.Runtime
                    : l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.Onnx) &&
                      (l.Subtask.Task.Type != TaskType.Train ||
                        l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.Training)))) &&
        (l.Device.ProtocolVersion >= Hardware.TensorProtocol ||
            !l.Subtask.ExecutionSpecJson.StartsWith(OnnxCompilerAdmission.SpecPrefix) &&
            (!l.Subtask.Pipeline || !l.Subtask.ExecutionSpecJson.StartsWith(PipelineSpec.TensorPrefix))) &&
        (!l.Subtask.Pipeline || l.Device.ProtocolVersion >= Hardware.ComponentProtocol ||
            !l.Subtask.ExecutionSpecJson.Contains(PipelineSpec.ComponentMarker)) &&
        (!l.Subtask.Cooperative || l.Device.ProtocolVersion >= DecoderPlacement.Zip64Protocol ||
            !l.Subtask.ExecutionSpecJson.Contains(LanguageSpec.Zip64Marker)) &&
        (l.Device.ProtocolVersion >= Hardware.CaptureProtocol ||
            !l.Subtask.ExecutionSpecJson.Contains(IterationProgram.Marker) &&
            !l.Subtask.ExecutionSpecJson.Contains(KernelProfileDto.Marker) &&
            !l.Subtask.ExecutionSpecJson.Contains(OnnxPackageDto.CaptureMarker) &&
            // A V4 compiler cannot prove accelerator compatibility. Only let
            // it finish a plan committed on this exact grant before rollout.
            (!l.Subtask.Task.RequiresGpu && !l.Subtask.Task.RequiresNpu && l.Subtask.Task.RequiredVideoMemoryBytes == 0 ||
                !l.Subtask.ExecutionSpecJson.Contains(OnnxCompilerAdmission.CompilerMarker) ||
                l.Subtask.Task.ExecutionPlans.Any(p => p.Id == l.SubtaskId && p.CompilerLeaseId == l.Id)) &&
            (l.Subtask.Pipeline || l.Subtask.Cooperative || !l.Subtask.ExecutionSpecJson.Contains(PartitioningOptionsDto.TensorMarker)) &&
            (l.Subtask.Task.Type != TaskType.Train || !l.Subtask.ExecutionSpecJson.Contains(TrainingExecutionSpec.ProtocolMarker)));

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

    // The device-independent test also acts as a single existence check. A queue
    // of deferred ranks needs placement, not a scan of every model on every PC.
    // Keep unpriced legacy ranks eligible even when they have no layer cache key.
    private static readonly Expression<Func<Subtask, bool>> ReadyForOffer = s =>
        (s.Status == SubtaskStatus.Pending || s.Status == SubtaskStatus.Failed && s.RequiresReassignment) &&
        (!s.Cooperative || !s.Pipeline && (s.OnnxModelBlobUri != null || s.Task.PricingJson == null));

    // Filter the same bounded device page before TOP. No SQL or extra device
    // profile is fetched for direct eligibility. Reservation rechecks consent.
    internal static IAsyncEnumerable<Candidate> Candidates(AppDbContext db, Guid[] devices, Guid jobId,
        string providerId, DateTime retryBefore, int window, int maxPairs, int cooperativeLimit,
        Guid? activationSource, bool personalOnly, Guid? cohort) =>
        CandidateQuery(db, devices, jobId, providerId, retryBefore, window, maxPairs, cooperativeLimit,
            activationSource, personalOnly, cohort, LiveWorkers.GuidanceDevices(devices));

    private static readonly Func<AppDbContext, Guid[], Guid, string, DateTime, int, int, int, Guid?, bool, Guid?, Guid[],
        IAsyncEnumerable<Candidate>> CandidateQuery =
        EF.CompileAsyncQuery((AppDbContext db, Guid[] devices, Guid jobId, string providerId,
            DateTime retryBefore, int window, int maxPairs, int cooperativeLimit, Guid? activationSource, bool personalOnly,
            Guid? cohort, Guid[] direct) =>
            (from d in db.Devices.AsNoTracking()
             join usage in db.Subtasks.Where(OccupiesWorker)
                 .Where(s => s.DeviceId != null && devices.Contains(s.DeviceId.Value))
                 .GroupBy(s => s.DeviceId)
                 .Select(g => new
                 {
                     Device = g.Key,
                     Active = g.Count(),
                     Network = g.Sum(s => s.RequiredNetworkMbps),
                     Ram = g.Sum(s => Math.Ceiling(s.RequiredRamBytes /
                         (s.ResourceSafetyFactor >= 0.50m ? (double)s.ResourceSafetyFactor : 0.50d))),
                     Video = g.Sum(s => Math.Ceiling(s.RequiredVideoMemoryBytes /
                         (s.ResourceSafetyFactor >= 0.50m ? (double)s.ResourceSafetyFactor : 0.50d))),
                     Disk = g.Sum(s => Math.Ceiling(s.RequiredDiskBytes /
                         (s.ResourceSafetyFactor >= 0.50m ? (double)s.ResourceSafetyFactor : 0.50d)))
                 }) on d.Id equals usage.Device into usageGroup
             from used in usageGroup.DefaultIfEmpty()
             let active = (int?)used.Active ?? 0
             let profiled = d.ProtocolVersion >= Hardware.ProfileProtocol
             let unified = profiled && d.HardwareCapabilitiesJson != null &&
                 d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Unified)
             let ram = d.AvailableRamBytes - ((long?)used.Ram ?? 0) - (unified ? ((long?)used.Video ?? 0) : 0)
             let video = d.AvailableVideoMemoryBytes - ((long?)used.Video ?? 0)
             let disk = d.AvailableDiskBytes - ((long?)used.Disk ?? 0)
             let network = (d.NetworkMbps ?? 0) - (profiled ? ((double?)used.Network ?? 0) : 0)
             where db.Subtasks.Where(ReadyForOffer).Any(row => row.PendingActivationId == activationSource) &&
                   devices.Contains(d.Id) && d.IsConnected && d.LastConnectionId != null &&
                   d.ProtocolVersion >= 2 && d.CapabilitiesMeasuredAtUtc != null && d.Provider.IsActive &&
                   (providerId == "" || d.ProviderUserId == providerId) && active < d.MaxConcurrentTasks
             // A semi-join on eligible IDs lets SQL Server reuse a list of IDs, avoiding a
             // sort of all deferred execution specs for every connected PC before TOP.
             from s in db.Subtasks
                 .Where(s => db.Subtasks.Where(ReadyForOffer).Any(row => row.Id == s.Id) &&
                     s.PendingActivationId == activationSource && (jobId == Guid.Empty || s.Id == jobId) &&
                     (cohort == null || s.TaskId == cohort && s.Cooperative) &&
                     s.Task.Status != TaskState.Failed && s.Task.Status != TaskState.Completed &&
                     s.Task.User.IsActive &&
                     s.ResourceSafetyFactor >= 0.50m && s.ResourceSafetyFactor <= 0.80m &&
                     (!s.Cooperative || s.ShardCount > 0 && s.ShardCount <= cooperativeLimit) &&
                     (s.Task.UserId == d.ProviderUserId
                         ? s.Task.Personal || s.Task.Mixed
                         : !personalOnly && !s.Task.Personal && !d.PersonalOnly && s.Task.User.Balance > 0 &&
                             (d.MinimumGrossHourly <= 0 || s.Task.ReferenceHourly >= d.MinimumGrossHourly)) &&
                     // During the retry window reserve healthy stages for their own PC. If that
                     // PC leaves as well, the normal placement fallback can take over later.
                     (!s.Cooperative || s.RequiresReassignment || s.PreferredDeviceId == null ||
                         s.PreferredDeviceId == d.Id || s.LastCommandAtUtc == null || s.LastCommandAtUtc <= retryBefore ||
                         !s.ExecutionLeases.Any()) &&
                     (s.PreviousDeviceId == null || s.PreviousDeviceId != d.Id || s.ReassignmentRequestedAtUtc <= retryBefore) &&
                     (!s.Cooperative || d.SupportsLanguage && d.ProtocolVersion >= Hardware.NativeDecoderProtocol &&
                         s.RequiredRamBytes <= d.LanguageMemoryBytes && s.RequiredDiskBytes <= d.LanguageCacheBytes &&
                         !d.Subtasks.Any(activeJob => activeJob.Cooperative &&
                             (activeJob.Status == SubtaskStatus.Assigned || activeJob.Status == SubtaskStatus.Executing))) &&
                     (!profiled || d.HardwareCapabilitiesJson != null &&
                         (s.Cooperative
                             ? s.Task.Type != TaskType.Train || d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Lora)
                             : s.Pipeline || d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Onnx) &&
                                 (s.Task.Type != TaskType.Train ||
                                     d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Training)))) &&
                     // The three execution envelopes are disjoint. Keep the protocol predicate
                     // together so a decoder job is not scanned for every possible ONNX marker.
                     (s.Cooperative
                         ? (d.ProtocolVersion >= DecoderPlacement.Zip64Protocol ||
                                !s.ExecutionSpecJson.Contains(LanguageSpec.Zip64Marker)) &&
                           (d.ProtocolVersion >= (s.Task.Type == TaskType.Train ? Hardware.TensorTrainingProtocol : Hardware.TensorProtocol) ||
                                s.OnnxModelBlobUri == null || !s.OnnxModelBlobUri.Contains(LanguageStageDto.TensorMarker))
                         : s.Pipeline
                             ? d.SupportsPipelines && d.PipelineRuntime == Compute.Hub.PipelineBundle.Runtime &&
                               !s.ExecutionSpecJson.StartsWith(PipelineSpec.WaitingPrefix) &&
                               (d.ProtocolVersion >= Hardware.TensorProtocol || !s.ExecutionSpecJson.StartsWith(PipelineSpec.TensorPrefix)) &&
                               (d.ProtocolVersion >= Hardware.ComponentProtocol || !s.ExecutionSpecJson.Contains(PipelineSpec.ComponentMarker)) &&
                               (direct.Contains(d.Id) || !s.ExecutionSpecJson.StartsWith(PipelineSpec.GuidancePrefix)) &&
                               (d.LanguageMemoryBytes == 0 || s.RequiredRamBytes <= d.LanguageMemoryBytes)
                             : (d.ProtocolVersion >= Hardware.TensorProtocol || !s.ExecutionSpecJson.StartsWith(OnnxCompilerAdmission.SpecPrefix)) &&
                               (d.ProtocolVersion >= Hardware.CaptureProtocol ||
                                   !s.ExecutionSpecJson.Contains(IterationProgram.Marker) &&
                                   !s.ExecutionSpecJson.Contains(KernelProfileDto.Marker) &&
                                   !s.ExecutionSpecJson.Contains(OnnxPackageDto.CaptureMarker) &&
                                   (!s.Task.RequiresGpu && !s.Task.RequiresNpu && s.Task.RequiredVideoMemoryBytes == 0 ||
                                       !s.ExecutionSpecJson.Contains(OnnxCompilerAdmission.CompilerMarker)) &&
                                   !s.ExecutionSpecJson.Contains(PartitioningOptionsDto.TensorMarker) &&
                                   (s.Task.Type != TaskType.Train || !s.ExecutionSpecJson.Contains(TrainingExecutionSpec.ProtocolMarker)))) &&
                     // A decimal(4,3) factor otherwise causes EF to cast whole byte counts to decimal(4,3).
                     // MatchPlanner also rechecks the exact decimal budget with concurrent reservations.
                     s.RequiredRamBytes > 0 && s.RequiredRamBytes <=
                         ram * (double)s.ResourceSafetyFactor - (unified ? s.RequiredVideoMemoryBytes : 0) &&
                     s.RequiredVideoMemoryBytes >= 0 && s.RequiredVideoMemoryBytes <= video * (double)s.ResourceSafetyFactor &&
                     s.RequiredDiskBytes >= 0 && s.RequiredDiskBytes <= disk * (double)s.ResourceSafetyFactor &&
                     ((!s.RequiresGpu && s.RequiredVideoMemoryBytes == 0) ||
                         d.HasGpu && d.ExecutionProvider == "gpu" && video > 0) &&
                     (!s.RequiresNpu || d.HasNpu && (d.ExecutionProvider == "npu" || d.ExecutionProvider == "gpu") &&
                         (s.RequiredComputeTops <= 0 || d.ExecutionProvider == "npu")) &&
                     (s.RequiredNetworkMbps <= 0 || network >= s.RequiredNetworkMbps) &&
                     (s.RequiredComputeTops <= 0 || d.ComputeTops >= s.RequiredComputeTops) &&
                     !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null ||
                         l.DeviceId == d.Id && l.ReleasedAtUtc > retryBefore &&
                         !(s.Cooperative && !s.RequiresReassignment && s.PreferredDeviceId == d.Id)))
                 .OrderByDescending(s => s.RequiresReassignment)
                 .ThenBy(s => s.CreatedAt).ThenBy(s => s.Id)
                 .Take(window)
             orderby s.RequiresReassignment descending, s.CreatedAt, s.Id, d.Id
             select new Candidate(d.Id, d.ProviderUserId, d.LastConnectionId!, ram, video, disk,
                 active, d.MaxConcurrentTasks - active, d.ComputeTops ?? 0, network,
                 d.NetworkLatencyMs ?? double.MaxValue, s.Id, s.TaskId, s.BatchGroupId, s.CreatedAt,
                 // Prefer a previous shard's warm session over a model merely present on disk.
                 s.RequiresReassignment, s.PreferredDeviceId == d.Id ? 2 : s.OnnxModelBlobUri != null &&
                    d.CachedModels.Any(m => m.ModelUrl == s.OnnxModelBlobUri) ? 1 : 0,
                 s.RequiredRamBytes, s.RequiredVideoMemoryBytes, s.RequiredDiskBytes, s.ResourceSafetyFactor,
                s.Cooperative, s.ShardIndex, s.ShardCount, d.CapabilitiesMeasuredAtUtc!.Value, d.ProtocolVersion,
                s.Cooperative && d.ProtocolVersion < DecoderPlacement.Zip64Protocol &&
                    !s.ExecutionSpecJson.Contains(LanguageSpec.ReaderKey) &&
                    s.ExecutionSpecJson.Contains(LanguageSpec.ArchiveSuffix),
                unified, profiled ? s.RequiredNetworkMbps : 0))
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
                RequiredVideoMemoryBytes = s.Task.RequiredVideoMemoryBytes,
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
            l.Subtask.PendingActivationId, l.Subtask.ActivationOfferJson, l.Subtask.Task.Mixed)
            { ProtocolVersion = l.Device.ProtocolVersion };

    internal static readonly Func<AppDbContext, Guid, Guid, Guid, string, string?, CancellationToken,
        Task<LeaseSnapshot?>> Lease =
        EF.CompileAsyncQuery((AppDbContext db, Guid leaseId, Guid jobId, Guid deviceId, string providerId,
            string? connection, CancellationToken ct) => db.ExecutionLeases.AsNoTracking()
            .Where(SupportsGraph)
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
            .Where(SupportsGraph)
            .Where(l => ids.Contains(l.Id) && l.Subtask.Cooperative && l.Device.IsConnected &&
                l.Device.SupportsLanguage && l.Device.ProtocolVersion >= Hardware.NativeDecoderProtocol &&
                (l.Device.ProtocolVersion >= (l.Subtask.Task.Type == TaskType.Train ? Hardware.TensorTrainingProtocol : Hardware.TensorProtocol) ||
                    l.Subtask.OnnxModelBlobUri == null ||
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
                    ExecutionSpecJson = s.Cooperative && s.Device!.ProtocolVersion < DecoderPlacement.Zip64Protocol &&
                        !s.ExecutionSpecJson.Contains(LanguageSpec.ReaderKey) &&
                        s.ExecutionSpecJson.Contains(LanguageSpec.ArchiveSuffix) ? s.ExecutionSpecJson : "",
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
            .Where(OccupiesWorker)
            .Where(s => (s.NextHeartbeatDueAtUtc == null || s.NextHeartbeatDueAtUtc <= now) &&
                !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null && l.ExpiresAtUtc > now))
            .OrderBy(s => s.NextHeartbeatDueAtUtc).ThenBy(s => s.Id)
            .Take(take)
            .Select(s => new Expiry(s.Id, s.TaskId, s.Task.FillBindingsViaApi, s.PriorAttempts + s.ExecutionLeases.Count() -
                (s.Cooperative ? s.TimelineEvents.Count(e => e.EventType == "peer-paused") : 0),
                s.Task.Status == TaskState.Completed || s.Task.Status == TaskState.Failed,
                s.Cooperative ? s.ShardCount : 0, s.ActivationOfferJson != null, s.PendingActivationId,
                s.Pipeline && s.Params.StartsWith(GuidanceSeat.Marker))
            {
                // Only an unfinished grant from before rollout gets a free
                // replacement. Its successor will carry a real V5 profile.
                UpgradeCompiler = s.Task.Type == TaskType.Inference &&
                    (s.Task.RequiresGpu || s.Task.RequiresNpu || s.Task.RequiredVideoMemoryBytes > 0) &&
                    s.ExecutionSpecJson.Contains(OnnxCompilerAdmission.CompilerMarker) &&
                    !s.ExecutionSpecJson.Contains(KernelProfileDto.Marker) &&
                    s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null && l.Device.ProtocolVersion < Hardware.CaptureProtocol &&
                        !s.Task.ExecutionPlans.Any(p => p.Id == s.Id && p.CompilerLeaseId == l.Id))
            }));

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
