using System.Runtime.CompilerServices;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using Microsoft.EntityFrameworkCore;
using Hardware = InfiniteGPU.Contracts.Models.HardwareCapabilitiesDto;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

/// <summary>One snapshot for the whole plan. The dispatch transaction still checks each actual reservation.</summary>
internal static class WorkerOffers
{
    internal enum Engine { Onnx, Pipeline, Language, WaitingLanguage, ComponentPipeline, Region }

    internal sealed record Request(Engine Engine, string Owner, RunTarget Target, decimal? Hourly, string Checkpoint);

    internal sealed record Offer(Guid Id, string Owner, bool PersonalOnly, decimal MinimumHourly,
        long Ram, long Video, long Disk, long ProcessLimit, double? Bandwidth, double? Network, double? Latency,
        double? Tops, bool Gpu, bool Npu, string? Provider, long CacheLimit, string? Cached, int ProtocolVersion = 0,
        bool OnnxTraining = true, bool LoraTraining = true, bool UnifiedMemory = false,
        string? ConnectionId = null, bool Busy = false, DateTime? MeasuredAt = null, double UsedTops = 0)
    {
        internal bool Eligible(string owner, bool personal, bool mixed, decimal hourly) =>
            Owner == owner ? personal || mixed : !personal && !PersonalOnly && MinimumHourly <= hourly;

        internal WorkerProfile LanguageProfile(string? requester = null)
        {
            long limit = Gpu ? ProcessBudget.ProjectionStageLimit(ProcessLimit, WorkerProfile.Usable(Ram),
                WorkerProfile.Usable(Video), UnifiedMemory) : 0;
            return new(Id, Ram, Disk, ProcessLimit, CacheLimit, Bandwidth, Network, Latency, Cached,
                true, LiveWorkers.DirectLanguage(Id))
            {
                SupportsTensorTraining = LoraTraining,
                Owned = Owner == requester,
                MinimumHourly = Owner == requester ? 0m : MinimumHourly,
                ProjectionStageLimit = limit,
                ProjectionTimings = limit > 0 ? ProjectionTimings() : null
            };
        }

        private ProjectionTimingsDto? ProjectionTimings()
        {
            var hardware = LiveWorkers.CapabilitiesFor(Id, Owner, ConnectionId);
            return hardware is { SupportsLanguage: true, Engines: { AcceleratorsAllowed: true, GpuVerified: true } }
                ? hardware.Engines.ProjectionTimings : null;
        }
    }

    // Keep filters and reservations consistent with DispatchQueries.Candidates. Compilers release their
    // own slots before the graph runs. All other reservations must remain charged to their respective PCs.
    private static readonly Func<AppDbContext, Guid[], Guid[], string, RunTarget, decimal?, string, DateTime, Engine, IAsyncEnumerable<Offer>>
        Offers = EF.CompileAsyncQuery((AppDbContext context, Guid[] devices, Guid[] compilers, string owner, RunTarget target,
            decimal? hourly, string checkpoint, DateTime since, Engine engine) =>
            (from d in context.Devices.TagWith("Dispatch.Offers").AsNoTracking()
             where devices.Contains(d.Id) && d.IsConnected && d.LastConnectionId != null && d.Provider.IsActive &&
                   d.ProtocolVersion == Hardware.ProfileProtocol && d.CapabilitiesMeasuredAtUtc >= since &&
                   d.HardwareCapabilitiesJson != null &&
                   (engine != Engine.Onnx && engine != Engine.Region || d.HardwareCapabilitiesJson.Contains(WorkerEngines.Onnx) ||
                       engine == Engine.Region && d.HardwareCapabilitiesJson.Contains(WorkerEngines.Portable)) &&
                   (engine != Engine.Pipeline && engine != Engine.ComponentPipeline ||
                    d.SupportsPipelines && d.PipelineRuntime == PipelineBundle.Runtime) &&
                   (engine != Engine.Language && engine != Engine.WaitingLanguage ||
                    d.SupportsLanguage &&
                    d.LanguageMemoryBytes > 0 && d.LanguageCacheBytes > 0) &&
                   // An unscoped region batch shares an offer scan. Each election enforces its
                   // own target, account, private flag and provider's minimum before ranking.
                   (engine == Engine.Onnx || engine == Engine.WaitingLanguage ||
                    engine == Engine.Region && owner == "" || (d.ProviderUserId == owner
                       ? target != RunTarget.Network
                       : target != RunTarget.Personal && !d.PersonalOnly && (hourly == null || d.MinimumGrossHourly <= hourly)))
             join usage in context.Subtasks.Where(DispatchQueries.OccupiesWorker)
                 .Where(s => s.DeviceId != null && devices.Contains(s.DeviceId.Value) && !compilers.Contains(s.Id))
                 .GroupBy(s => s.DeviceId)
                 .Select(g => new
                 {
                     Device = g.Key,
                     Active = g.Count(),
                     Network = g.Sum(s => s.RequiredNetworkMbps),
                     Compute = g.Sum(s => s.RequiredComputeTops),
                     Sessions = g.Count(s => s.Cooperative),
                     Ram = g.Sum(s => Math.Ceiling(s.RequiredRamBytes /
                         (s.ResourceSafetyFactor >= .5m ? (double)s.ResourceSafetyFactor : .5d)) +
                         (s.ExecutionStateJson != null && s.ExecutionStateJson.StartsWith(AutomaticOnnx.Prefix)
                             ? Math.Ceiling(OnnxMemory.AcceleratorOverhead /
                                 (s.ResourceSafetyFactor >= .5m ? (double)s.ResourceSafetyFactor : .5d)) : 0)),
                     Video = g.Sum(s => Math.Ceiling((s.ExecutionStateJson != null &&
                         s.ExecutionStateJson.StartsWith(AutomaticOnnx.GpuPrefix)
                             ? s.Task.RegionExpiresAtUtc != null
                                 ? WorkerEngineProfileDto.PortableTensorBytes : s.RequiredRamBytes
                             : s.RequiredVideoMemoryBytes) /
                         (s.ResourceSafetyFactor >= .5m ? (double)s.ResourceSafetyFactor : .5d))),
                     Disk = g.Sum(s => Math.Ceiling(s.RequiredDiskBytes /
                         (s.ResourceSafetyFactor >= .5m ? (double)s.ResourceSafetyFactor : .5d)))
                 }) on d.Id equals usage.Device into usageGroup
             from used in usageGroup.DefaultIfEmpty()
             let unified = d.HardwareCapabilitiesJson != null &&
                 d.HardwareCapabilitiesJson.Contains(WorkerEngines.Unified)
             let ram = d.AvailableRamBytes - ((long?)used.Ram ?? 0) - (unified ? ((long?)used.Video ?? 0) : 0)
             let video = d.AvailableVideoMemoryBytes - ((long?)used.Video ?? 0)
             let disk = d.AvailableDiskBytes - ((long?)used.Disk ?? 0)
             let network = d.NetworkMbps - ((double?)used.Network ?? 0)
             let compute = d.ComputeTops - ((double?)used.Compute ?? 0)
             let busy = ((int?)used.Active ?? 0) >= d.MaxConcurrentTasks
             where (!busy || engine == Engine.Region) && ram > 0 && disk > 0 &&
                   (engine != Engine.Language && engine != Engine.WaitingLanguage || ((int?)used.Sessions ?? 0) == 0)
             select new Offer(d.Id, d.ProviderUserId, d.PersonalOnly, d.MinimumGrossHourly,
                 ram, video, disk, d.LanguageMemoryBytes, d.MemoryBandwidthGBps, network < 0 ? 0 : network,
                 d.NetworkLatencyMs, compute < 0 ? 0 : compute, d.HasGpu, d.HasNpu, d.ExecutionProvider,
                 d.LanguageCacheBytes, engine == Engine.Onnx || engine == Engine.WaitingLanguage || engine == Engine.Region ? null : engine == Engine.Language ?
                     d.CachedModels.Where(m => m.ModelUrl.StartsWith(checkpoint))
                         .OrderByDescending(m => m.LastAccessedAtUtc).ThenBy(m => m.ModelUrl)
                         .Select(m => m.ModelUrl).FirstOrDefault() :
                     d.CachedModels.Any(m => m.ModelUrl == checkpoint) ? checkpoint : null, d.ProtocolVersion,
                 d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Training),
                 d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Lora),
                 unified, d.LastConnectionId, busy, d.CapabilitiesMeasuredAtUtc, (double?)used.Compute ?? 0)).Take(PageSize));

    internal const int PageSize = 512;

    internal static async IAsyncEnumerable<Offer> ReadAsync(AppDbContext db, DateTime since,
        Guid[] compilers, Request selection,
        [EnumeratorCancellation] CancellationToken ct, Guid[]? candidates = null)
    {
        // The device list occurs twice. Keep both lists and the bounded dispatch batch below 2100 SQL parameters.
        var devices = candidates ?? LiveWorkers.Identifiers(selection.Target == RunTarget.Personal ? selection.Owner : null);
        foreach (var page in devices.Chunk(PageSize))
        {
            await foreach (var item in Offers(db, page, compilers, selection.Owner, selection.Target,
                selection.Hourly, selection.Checkpoint, since, selection.Engine)
                .WithCancellation(ct))
                yield return item;
        }
    }
}
