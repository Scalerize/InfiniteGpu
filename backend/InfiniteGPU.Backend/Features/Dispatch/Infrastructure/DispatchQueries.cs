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

internal sealed record Expiry(Guid SubtaskId, Guid TaskId, bool Api, int Attempts, bool Terminal, int CooperativeSize, bool Offered = false, Guid? PendingActivationId = null, bool Guidance = false);
internal sealed record CooperativeJob(Guid SubtaskId, Guid TaskId, int Attempts, bool Expired);

/// <summary>Compiled SQL Server reads. Bounded Guid arrays are expanded to scalar SQL parameters by EF 10.</summary>
internal static class DispatchQueries
{
    // A provisional prediction with a receipt has released its lease. It
    // remains visible until settlement, without consuming its PC's next slot.
    internal static readonly Expression<Func<Subtask, bool>> OccupiesWorker = s =>
        (s.Status == SubtaskStatus.Assigned || s.Status == SubtaskStatus.Executing) &&
        (s.PendingActivationId == null || !s.Pipeline || s.MeterJson == null);

    // Capabilities, consent and available engines may change on reconnect. Check the
    // current offer for every renewal, read and compiler submission on an existing lease.
    internal static readonly Expression<Func<ExecutionLease, bool>> SupportsGraph = l =>
        l.Device.ProtocolVersion == Hardware.ProfileProtocol && l.Device.HardwareCapabilitiesJson != null &&
        // A new registration can change any of the three rates. A positive floor has to
        // be checked against the new profile and concurrent reservations before reuse.
        (l.ReleasedAtUtc != null || l.Subtask.RequiredComputeTops <= 0 ||
            l.Device.LastConnectedAtUtc <= l.AcquiredAtUtc) &&
        // A public offer can become private, or retain an INT8-only NPU, between
        // assignment and the worker's first read. Do not start that region.
        (l.ReleasedAtUtc != null || l.Subtask.Task.RegionExpiresAtUtc == null ||
            (l.Subtask.Status != SubtaskStatus.Assigned || !l.Device.PersonalOnly ||
                l.Subtask.Task.UserId == l.ProviderUserId) &&
            (!l.Subtask.RequiresGpu || l.Device.ComputeTops > 0 &&
                l.Device.TotalVideoMemoryBytes >= l.Subtask.RequiredVideoMemoryBytes) &&
            (!l.Subtask.RequiresNpu || EF.Functions.Like(l.Device.HardwareCapabilitiesJson, WorkerEngines.NpuRate) ||
                l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.FractionalNpuRate))) &&
        (l.ReleasedAtUtc != null || l.Subtask.ExecutionStateJson == null ||
            !l.Subtask.ExecutionStateJson.StartsWith(AutomaticOnnx.Prefix) ||
            l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.Automatic) &&
            (!l.Subtask.ExecutionStateJson.StartsWith(AutomaticOnnx.GpuPrefix) ||
                l.Device.HasGpu && l.Device.ExecutionProvider == "gpu" &&
                l.Device.TotalVideoMemoryBytes >= (l.Subtask.ExecutionSpecJson.Contains(WorkerEngines.PortableMarker)
                    ? WorkerEngineProfileDto.PortableTensorBytes : l.Subtask.RequiredRamBytes)) &&
            (l.Device.HasNpu || !l.Subtask.ExecutionStateJson.StartsWith(AutomaticOnnx.NpuPrefix) &&
                !l.Subtask.ExecutionStateJson.StartsWith(AutomaticOnnx.BothPrefix))) &&
        (!l.Subtask.ExecutionSpecJson.Contains(WorkerEngines.PhaseMarker) ||
            l.Subtask.Task.RegionExpiresAtUtc != null &&
            l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.LogicalPhases) &&
            (l.ReleasedAtUtc != null ||
                !l.Subtask.RequiresGpu && !l.Subtask.RequiresNpu && l.Subtask.RequiredVideoMemoryBytes == 0 ||
                l.Subtask.RequiresGpu != l.Subtask.RequiresNpu &&
                l.Device.LastConnectedAtUtc <= l.AcquiredAtUtc &&
                l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.Automatic) &&
                l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.TrainingTimings))) &&
        (!l.Subtask.ExecutionSpecJson.Contains(WorkerEngines.PortableMarker) ||
            l.Subtask.Task.RegionExpiresAtUtc != null && l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.Portable)) &&
        (l.ReleasedAtUtc != null ||
            (!l.Subtask.RequiresGpu && l.Subtask.RequiredVideoMemoryBytes == 0 ||
                l.Device.HasGpu && l.Device.ExecutionProvider == "gpu") &&
            (!l.Subtask.RequiresNpu || l.Device.HasNpu && (l.Device.ExecutionProvider == "npu" ||
                l.Device.ExecutionProvider == "gpu"))) &&
        (l.Subtask.Cooperative
            ? l.Device.SupportsLanguage && (l.Subtask.Task.Type != TaskType.Train ||
                l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.Lora))
            : l.Subtask.Pipeline
                ? l.Device.SupportsPipelines && l.Device.PipelineRuntime == Compute.Hub.PipelineBundle.Runtime
                : l.Subtask.Task.RegionExpiresAtUtc != null && l.Subtask.Task.Type == TaskType.Inference &&
                    l.Subtask.ExecutionSpecJson.Contains(WorkerEngines.PortableMarker) &&
                    l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.Portable) ||
                  l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.Onnx) &&
                  (l.Subtask.Task.Type != TaskType.Train ||
                    l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.Training)));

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
                    (s.Task.RegionExpiresAtUtc == null || s.Task.RegionExpiresAtUtc > DateTime.UtcNow) &&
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
        Guid? activationSource, bool personalOnly, Guid? cohort, bool electRegions = false) =>
        CandidateQuery(db, devices, jobId, providerId, retryBefore, window, maxPairs, cooperativeLimit,
            activationSource, personalOnly, cohort, LiveWorkers.GuidanceDevices(devices), electRegions);

    private static readonly Func<AppDbContext, Guid[], Guid, string, DateTime, int, int, int, Guid?, bool, Guid?, Guid[], bool,
        IAsyncEnumerable<Candidate>> CandidateQuery =
        EF.CompileAsyncQuery((AppDbContext db, Guid[] devices, Guid jobId, string providerId,
            DateTime retryBefore, int window, int maxPairs, int cooperativeLimit, Guid? activationSource, bool personalOnly,
            Guid? cohort, Guid[] direct, bool electRegions) =>
            (from d in db.Devices.AsNoTracking()
             join usage in db.Subtasks.Where(OccupiesWorker)
                 .Where(s => s.DeviceId != null && devices.Contains(s.DeviceId.Value))
                 .GroupBy(s => s.DeviceId)
                 .Select(g => new
                 {
                     Device = g.Key,
                     Active = g.Count(),
                     Network = g.Sum(s => s.RequiredNetworkMbps),
                     Compute = g.Sum(s => s.RequiredComputeTops),
                     Ram = g.Sum(s => Math.Ceiling(s.RequiredRamBytes /
                         (s.ResourceSafetyFactor >= 0.50m ? (double)s.ResourceSafetyFactor : 0.50d)) +
                         (s.ExecutionStateJson != null && s.ExecutionStateJson.StartsWith(AutomaticOnnx.Prefix)
                             ? Math.Ceiling(OnnxMemory.AcceleratorOverhead /
                                 (s.ResourceSafetyFactor >= 0.50m ? (double)s.ResourceSafetyFactor : 0.50d)) : 0)),
                     Video = g.Sum(s => Math.Ceiling((s.ExecutionStateJson != null &&
                         s.ExecutionStateJson.StartsWith(AutomaticOnnx.GpuPrefix)
                             ? s.Task.RegionExpiresAtUtc != null
                                 ? WorkerEngineProfileDto.PortableTensorBytes : s.RequiredRamBytes
                             : s.RequiredVideoMemoryBytes) /
                         (s.ResourceSafetyFactor >= 0.50m ? (double)s.ResourceSafetyFactor : 0.50d))),
                     Disk = g.Sum(s => Math.Ceiling(s.RequiredDiskBytes /
                         (s.ResourceSafetyFactor >= 0.50m ? (double)s.ResourceSafetyFactor : 0.50d)))
                 }) on d.Id equals usage.Device into usageGroup
             from used in usageGroup.DefaultIfEmpty()
             let active = (int?)used.Active ?? 0
             let unified = d.HardwareCapabilitiesJson != null &&
                 d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Unified)
             let ram = d.AvailableRamBytes - ((long?)used.Ram ?? 0) - (unified ? ((long?)used.Video ?? 0) : 0)
             let video = d.AvailableVideoMemoryBytes - ((long?)used.Video ?? 0)
             let disk = d.AvailableDiskBytes - ((long?)used.Disk ?? 0)
             let network = (d.NetworkMbps ?? 0) - ((double?)used.Network ?? 0)
             let compute = (d.ComputeTops ?? 0) - ((double?)used.Compute ?? 0)
             where db.Subtasks.Where(ReadyForOffer).Any(row => row.PendingActivationId == activationSource) &&
                   devices.Contains(d.Id) && d.IsConnected && d.LastConnectionId != null &&
                   d.ProtocolVersion == Hardware.ProfileProtocol && d.HardwareCapabilitiesJson != null &&
                   d.CapabilitiesMeasuredAtUtc != null && d.Provider.IsActive &&
                   (providerId == "" || d.ProviderUserId == providerId) && active < d.MaxConcurrentTasks
             // A semi-join on eligible IDs lets SQL Server reuse a list of IDs, avoiding a
             // sort of all deferred execution specs for every connected PC before TOP.
             from s in db.Subtasks
                 .Where(s => db.Subtasks.Where(ReadyForOffer).Any(row => row.Id == s.Id) &&
                     s.PendingActivationId == activationSource && (jobId == Guid.Empty || s.Id == jobId) &&
                     // A measured Mixed graph must compare public and owned PCs in the
                     // same window. Leave all other jobs on the private-first path.
                     (!personalOnly || !s.Task.Mixed || s.Task.Type != TaskType.Inference || s.Task.RegionExpiresAtUtc != null ||
                         s.Cooperative || s.Pipeline || s.RequiresGpu || s.RequiresNpu || s.RequiredVideoMemoryBytes > 0 ||
                         s.OnnxModelBlobUri == null || s.ExecutionSpecJson.Contains(OnnxCompilerAdmission.CompilerMarker) ||
                         !s.ExecutionSpecJson.Contains(GraphRanking.WorkPrefix)) &&
                     (cohort == null || s.TaskId == cohort && s.Cooperative) &&
                     s.Task.Status != TaskState.Failed && s.Task.Status != TaskState.Completed &&
                     (s.Task.RegionExpiresAtUtc == null || s.Task.RegionExpiresAtUtc > DateTime.UtcNow) &&
                     // A region probe is never grantable. The lease transaction must elect a
                     // fresh compatible processor before MatchPlanner accepts the pair.
                     (electRegions || s.Task.RegionExpiresAtUtc == null || s.PreferredDeviceId == null || s.PreferredDeviceId == d.Id) &&
                     (!s.ExecutionSpecJson.Contains(WorkerEngines.PhaseMarker) ||
                         s.Task.RegionExpiresAtUtc != null &&
                         (electRegions || !s.RequiresGpu && !s.RequiresNpu && s.RequiredVideoMemoryBytes == 0) &&
                         d.HardwareCapabilitiesJson != null && d.HardwareCapabilitiesJson!.Contains(WorkerEngines.LogicalPhases)) &&
                     (electRegions && s.Task.RegionExpiresAtUtc != null || !s.ExecutionSpecJson.Contains(WorkerEngines.PortableMarker) ||
                         s.Task.RegionExpiresAtUtc != null && d.HardwareCapabilitiesJson != null &&
                         d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Portable)) &&
                     s.Task.User.IsActive &&
                     s.ResourceSafetyFactor >= 0.50m && s.ResourceSafetyFactor <= 0.80m &&
                     (!s.Cooperative || s.ShardCount > 0 && s.ShardCount <= cooperativeLimit) &&
                     (s.Task.UserId == d.ProviderUserId
                         ? s.Task.Personal || s.Task.Mixed
                         : !personalOnly && !s.Task.Personal && !d.PersonalOnly && s.Task.User.Balance > 0 &&
                             (electRegions && s.Task.RegionExpiresAtUtc != null ||
                                 d.MinimumGrossHourly <= 0 || s.Task.ReferenceHourly >= d.MinimumGrossHourly)) &&
                     // During the retry window reserve healthy stages for their own PC. If that
                     // PC leaves as well, the normal placement fallback can take over later.
                     (!s.Cooperative || s.RequiresReassignment || s.PreferredDeviceId == null ||
                         s.PreferredDeviceId == d.Id || s.LastCommandAtUtc == null || s.LastCommandAtUtc <= retryBefore ||
                         !s.ExecutionLeases.Any()) &&
                     (s.PreviousDeviceId == null || s.PreviousDeviceId != d.Id || s.ReassignmentRequestedAtUtc <= retryBefore) &&
                     (!s.Cooperative || d.SupportsLanguage &&
                         s.RequiredRamBytes <= d.LanguageMemoryBytes && s.RequiredDiskBytes <= d.LanguageCacheBytes &&
                         !d.Subtasks.Any(activeJob => activeJob.Cooperative &&
                             (activeJob.Status == SubtaskStatus.Assigned || activeJob.Status == SubtaskStatus.Executing))) &&
                     (s.Cooperative
                         ? s.Task.Type != TaskType.Train || d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Lora)
                         : s.Pipeline
                             ? d.SupportsPipelines && d.PipelineRuntime == Compute.Hub.PipelineBundle.Runtime &&
                               !s.ExecutionSpecJson.StartsWith(PipelineSpec.WaitingPrefix) &&
                               (direct.Contains(d.Id) || !s.ExecutionSpecJson.StartsWith(PipelineSpec.GuidancePrefix)) &&
                               s.RequiredRamBytes <= d.LanguageMemoryBytes
                             : s.Task.RegionExpiresAtUtc != null && s.Task.Type == TaskType.Inference &&
                               (electRegions || s.ExecutionSpecJson.Contains(WorkerEngines.PortableMarker)) &&
                               d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Portable) ||
                               d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Onnx) &&
                               (s.Task.Type != TaskType.Train || d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Training))) &&
                     // A decimal(4,3) factor otherwise causes EF to cast whole byte counts to decimal(4,3).
                     // MatchPlanner also rechecks the exact decimal budget with concurrent reservations.
                     s.RequiredRamBytes > 0 && s.RequiredRamBytes <= ram * (double)s.ResourceSafetyFactor &&
                     s.RequiredDiskBytes >= 0 && s.RequiredDiskBytes <= disk * (double)s.ResourceSafetyFactor &&
                     (electRegions && s.Task.RegionExpiresAtUtc != null ||
                         (!unified || s.RequiredRamBytes <= ram * (double)s.ResourceSafetyFactor - s.RequiredVideoMemoryBytes) &&
                         s.RequiredVideoMemoryBytes >= 0 && s.RequiredVideoMemoryBytes <= video * (double)s.ResourceSafetyFactor &&
                         ((!s.RequiresGpu && s.RequiredVideoMemoryBytes == 0) ||
                             d.HasGpu && d.ExecutionProvider == "gpu" && video > 0) &&
                         (!s.RequiresNpu || d.HasNpu && (d.ExecutionProvider == "npu" || d.ExecutionProvider == "gpu"))) &&
                     (s.RequiredNetworkMbps <= 0 || network >= s.RequiredNetworkMbps) &&
                     // A multi-device PC can have a faster secondary processor. Its individual
                     // rates are taken from the matching live connection before the grant.
                     (s.RequiredComputeTops <= 0 || compute >= s.RequiredComputeTops ||
                         d.ExecutionProvider == "gpu" && !s.RequiresGpu ||
                         d.ExecutionProvider == "npu" && !s.RequiresNpu) &&
                     !s.ExecutionLeases.Any(l => l.ReleasedAtUtc == null ||
                         l.DeviceId == d.Id && l.ReleasedAtUtc > retryBefore &&
                         !(s.Cooperative && !s.RequiresReassignment && s.PreferredDeviceId == d.Id)))
                 .OrderByDescending(s => s.RequiresReassignment)
                 .ThenBy(s => s.CreatedAt).ThenBy(s => s.Id)
                 .Take(window)
             orderby s.RequiresReassignment descending, s.CreatedAt, s.Id, d.Id
             select new Candidate(d.Id, d.ProviderUserId, d.LastConnectionId!, ram, video, disk,
                 active, d.MaxConcurrentTasks - active, compute, network,
                 d.NetworkLatencyMs ?? double.MaxValue, s.Id, s.TaskId, s.BatchGroupId, s.CreatedAt,
                 // Prefer a previous shard's warm session over a model merely present on disk.
                 s.RequiresReassignment, s.PreferredDeviceId == d.Id ? 2 : s.OnnxModelBlobUri != null &&
                    d.CachedModels.Any(m => m.ModelUrl == s.OnnxModelBlobUri) ? 1 : 0,
                 s.RequiredRamBytes, s.RequiredVideoMemoryBytes, s.RequiredDiskBytes, s.ResourceSafetyFactor,
                s.Cooperative, s.ShardIndex, s.ShardCount, d.CapabilitiesMeasuredAtUtc!.Value, d.ProtocolVersion,
                unified, s.RequiredNetworkMbps, s.RequiredComputeTops,
                d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Automatic) &&
                s.Task.Type == TaskType.Inference && s.Task.PricingJson != null &&
                (s.Task.RegionExpiresAtUtc == null ||
                    s.ExecutionSpecJson.Contains(WorkerEngines.PortableMarker) &&
                    d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Portable)) &&
                !s.Cooperative && !s.Pipeline && !s.RequiresGpu && !s.RequiresNpu && s.RequiredVideoMemoryBytes == 0 &&
                s.OnnxModelBlobUri != null && !s.ExecutionSpecJson.Contains(OnnxCompilerAdmission.CompilerMarker) &&
                !s.ExecutionSpecJson.Contains("\"cpuOnly\":true"),
                electRegions && s.Task.RegionExpiresAtUtc != null,
                s.Task.Type == TaskType.Inference && s.Task.RegionExpiresAtUtc == null &&
                !s.Cooperative && !s.Pipeline && !s.RequiresGpu && !s.RequiresNpu && s.RequiredVideoMemoryBytes == 0 &&
                s.OnnxModelBlobUri != null && !s.ExecutionSpecJson.Contains(OnnxCompilerAdmission.CompilerMarker) &&
                s.ExecutionSpecJson.Contains(GraphRanking.WorkPrefix), s.Task.Mixed && s.Task.UserId == d.ProviderUserId,
                d.ExecutionProvider, (double?)used.Compute ?? 0,
                s.RequiresGpu || s.RequiredVideoMemoryBytes > 0 ? "gpu" : s.RequiresNpu ? "npu" : null))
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
            {
                ProtocolVersion = l.Device.ProtocolVersion,
                AutomaticClient = l.Device.HardwareCapabilitiesJson != null &&
                    l.Device.HardwareCapabilitiesJson.Contains(WorkerEngines.Automatic),
                PinnedProcessor = l.Subtask.ExecutionStateJson != null &&
                    (l.Subtask.ExecutionStateJson.StartsWith(AutomaticOnnx.PinnedGpuPrefix) ||
                     l.Subtask.ExecutionStateJson.StartsWith(AutomaticOnnx.PinnedNpuPrefix)),
                AutomaticGpu = l.Subtask.ExecutionStateJson != null &&
                    l.Subtask.ExecutionStateJson.StartsWith(AutomaticOnnx.GpuPrefix),
                AutomaticNpu = l.Subtask.ExecutionStateJson != null &&
                    (l.Subtask.ExecutionStateJson.StartsWith(AutomaticOnnx.NpuPrefix) ||
                     l.Subtask.ExecutionStateJson.StartsWith(AutomaticOnnx.BothPrefix)),
                RegionExpiresAtUtc = l.Subtask.Task.RegionExpiresAtUtc,
                RegionMaxOutputBytes = l.Subtask.Task.RegionMaxOutputBytes,
                TrainingRegion = l.Subtask.Task.RegionExpiresAtUtc != null &&
                    l.Subtask.ExecutionSpecJson.Contains(WorkerEngines.PhaseMarker)
                    ? new PhaseLease(l.Subtask.Task.PricingJson, l.Device.HardwareCapabilitiesJson,
                        l.Subtask.RequiresGpu, l.Subtask.RequiresNpu, l.Subtask.RequiredVideoMemoryBytes) : null
            };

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
                l.Device.SupportsLanguage &&
                l.Device.LastConnectionId != null && l.Device.Provider.IsActive &&
                l.Device.ProviderUserId == l.ProviderUserId && l.Subtask.DeviceId == l.DeviceId &&
                l.Subtask.AssignedProviderId == l.ProviderUserId &&
                (l.Subtask.Status != SubtaskStatus.Completed || l.ReleasedAtUtc == l.Subtask.CompletedAt) &&
                (l.Subtask.Task.Mixed || l.Subtask.Task.Personal == (l.Subtask.Task.UserId == l.ProviderUserId)) && l.Subtask.Task.User.IsActive)
            .Select(LeaseFields));

    internal static readonly Func<AppDbContext, Guid, CancellationToken, Task<bool>> HasIncomplete =
        EF.CompileAsyncQuery((AppDbContext db, Guid taskId, CancellationToken ct) =>
            db.Subtasks.Any(s => s.TaskId == taskId && s.Status != SubtaskStatus.Completed));

    internal sealed record Renewal(Subtask Job, PhaseLease? Region);

    internal static readonly Func<AppDbContext, Guid, string, Guid, CancellationToken, Task<Renewal?>> Heartbeat =
        EF.CompileAsyncQuery((AppDbContext db, Guid id, string providerId, Guid deviceId, CancellationToken ct) =>
            db.Subtasks.AsNoTracking().Where(s => s.Id == id && s.AssignedProviderId == providerId &&
                    s.DeviceId == deviceId && s.Task.User.IsActive &&
                    s.Task.Status != TaskState.Failed && s.Task.Status != TaskState.Completed &&
                    (s.Status == SubtaskStatus.Assigned || s.Status == SubtaskStatus.Executing))
                .Select(s => new Renewal(new Subtask
                {
                    Id = s.Id, TaskId = s.TaskId, DeviceId = s.DeviceId, AssignedProviderId = s.AssignedProviderId,
                    Status = s.Status, Progress = s.Progress, StartedAt = s.StartedAt,
                    CreatedAt = s.CreatedAt, AssignedAt = s.AssignedAt, RowVersion = s.RowVersion,
                    ExecutionStateJson = s.ExecutionStateJson,
                    ExecutionSpecJson = "",
                    Task = new TaskEntity { Id = s.TaskId, Type = s.Task.Type, UserId = s.Task.UserId }
                }, s.Task.RegionExpiresAtUtc != null && s.ExecutionSpecJson.Contains(WorkerEngines.PhaseMarker)
                    ? new PhaseLease(s.Task.PricingJson, s.Device!.HardwareCapabilitiesJson, s.RequiresGpu,
                        s.RequiresNpu, s.RequiredVideoMemoryBytes) : null)).SingleOrDefault());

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
                s.Pipeline && s.Params.StartsWith(GuidanceSeat.Marker))));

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
