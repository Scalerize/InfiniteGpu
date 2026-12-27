using System.Runtime.CompilerServices;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Compute.Hub;
using Microsoft.EntityFrameworkCore;
using Hardware = InfiniteGPU.Contracts.Models.HardwareCapabilitiesDto;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

/// <summary>One snapshot for the whole plan. The dispatch transaction still checks each actual reservation.</summary>
internal static class WorkerOffers
{
    internal enum Engine { Onnx, Pipeline, Language, WaitingLanguage, ComponentPipeline }

    internal sealed record Request(Engine Engine, string Owner, RunTarget Target, decimal? Hourly, string Checkpoint);

    internal sealed record Offer(Guid Id, string Owner, bool PersonalOnly, decimal MinimumHourly,
        long Ram, long Video, long Disk, long ProcessLimit, double? Bandwidth, double? Network, double? Latency,
        double? Tops, bool Gpu, bool Npu, string? Provider, long CacheLimit, string? Cached, int ProtocolVersion = 0,
        bool OnnxTraining = true, bool LoraTraining = true, bool UnifiedMemory = false)
    {
        internal bool Eligible(string owner, bool personal, bool mixed, decimal hourly) =>
            Owner == owner ? personal || mixed : !personal && !PersonalOnly && MinimumHourly <= hourly;

        internal Language.Domain.WorkerProfile LanguageProfile() =>
            new(Id, Ram, Disk, ProcessLimit, CacheLimit, Bandwidth, Network, Latency, Cached,
                ProtocolVersion >= Hardware.TensorProtocol, LiveWorkers.DirectLanguage(Id))
                { SupportsTensorTraining = ProtocolVersion >= Hardware.TensorTrainingProtocol };
    }

    // Keep filters and reservations consistent with DispatchQueries.Candidates. Compilers release their
    // own slots before the graph runs. All other reservations must remain charged to their respective PCs.
    private static readonly Func<AppDbContext, Guid[], Guid[], string, RunTarget, decimal?, string, DateTime, Engine, IAsyncEnumerable<Offer>>
        Offers = EF.CompileAsyncQuery((AppDbContext context, Guid[] devices, Guid[] compilers, string owner, RunTarget target,
            decimal? hourly, string checkpoint, DateTime since, Engine engine) =>
            (from d in context.Devices.TagWith("Dispatch.Offers").AsNoTracking()
             where devices.Contains(d.Id) && d.IsConnected && d.LastConnectionId != null && d.Provider.IsActive &&
                   d.ProtocolVersion >= 2 && d.CapabilitiesMeasuredAtUtc >= since &&
                   (engine != Engine.Onnx || d.ProtocolVersion < Hardware.ProfileProtocol ||
                    d.HardwareCapabilitiesJson != null && d.HardwareCapabilitiesJson.Contains(WorkerEngines.Onnx)) &&
                   (engine != Engine.Pipeline && engine != Engine.ComponentPipeline ||
                    d.SupportsPipelines && d.PipelineRuntime == PipelineBundle.Runtime) &&
                   (engine != Engine.ComponentPipeline || d.ProtocolVersion >= Hardware.ComponentProtocol) &&
                   (engine != Engine.Language && engine != Engine.WaitingLanguage ||
                    d.SupportsLanguage && d.ProtocolVersion >= Hardware.NativeDecoderProtocol &&
                    d.LanguageMemoryBytes > 0 && d.LanguageCacheBytes > 0) &&
                   (engine == Engine.Onnx || engine == Engine.WaitingLanguage || (d.ProviderUserId == owner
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
                     Sessions = g.Count(s => s.Cooperative),
                     Ram = g.Sum(s => Math.Ceiling(s.RequiredRamBytes /
                         (s.ResourceSafetyFactor >= .5m ? (double)s.ResourceSafetyFactor : .5d))),
                     Video = g.Sum(s => Math.Ceiling(s.RequiredVideoMemoryBytes /
                         (s.ResourceSafetyFactor >= .5m ? (double)s.ResourceSafetyFactor : .5d))),
                     Disk = g.Sum(s => Math.Ceiling(s.RequiredDiskBytes /
                         (s.ResourceSafetyFactor >= .5m ? (double)s.ResourceSafetyFactor : .5d)))
                 }) on d.Id equals usage.Device into usageGroup
             from used in usageGroup.DefaultIfEmpty()
             let profiled = d.ProtocolVersion >= Hardware.ProfileProtocol
             let unified = profiled && d.HardwareCapabilitiesJson != null &&
                 d.HardwareCapabilitiesJson.Contains(WorkerEngines.Unified)
             let ram = d.AvailableRamBytes - ((long?)used.Ram ?? 0) - (unified ? ((long?)used.Video ?? 0) : 0)
             let video = d.AvailableVideoMemoryBytes - ((long?)used.Video ?? 0)
             let disk = d.AvailableDiskBytes - ((long?)used.Disk ?? 0)
             let network = d.NetworkMbps - (profiled ? ((double?)used.Network ?? 0) : 0)
             where ((int?)used.Active ?? 0) < d.MaxConcurrentTasks && ram > 0 && disk > 0 &&
                   (engine != Engine.Language && engine != Engine.WaitingLanguage || ((int?)used.Sessions ?? 0) == 0)
             select new Offer(d.Id, d.ProviderUserId, d.PersonalOnly, d.MinimumGrossHourly,
                 ram, video, disk, d.LanguageMemoryBytes, d.MemoryBandwidthGBps, network < 0 ? 0 : network,
                 d.NetworkLatencyMs, d.ComputeTops, d.HasGpu, d.HasNpu, d.ExecutionProvider,
                 d.LanguageCacheBytes, engine == Engine.Onnx || engine == Engine.WaitingLanguage ? null : engine == Engine.Language ?
                     d.CachedModels.Where(m => m.ModelUrl.StartsWith(checkpoint))
                         .OrderByDescending(m => m.LastAccessedAtUtc).ThenBy(m => m.ModelUrl)
                         .Select(m => m.ModelUrl).FirstOrDefault() :
                     d.CachedModels.Any(m => m.ModelUrl == checkpoint) ? checkpoint : null, d.ProtocolVersion,
                 !profiled || d.HardwareCapabilitiesJson != null && d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Training),
                 !profiled || d.HardwareCapabilitiesJson != null && d.HardwareCapabilitiesJson!.Contains(WorkerEngines.Lora),
                 unified)).Take(PageSize));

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
