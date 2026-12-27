using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Planning;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

internal sealed class PipelineCapacityReader(AppDbContext db, TimeProvider clock, IOptions<DispatchOptions> limits)
    : IPipelineCapacityReader
{
    public async Task<PipelineCapacity> ReadAsync(string owner, RunTarget target, decimal hourly, string checkpoint,
        CancellationToken ct, bool requiresComponents = false)
    {
        var policy = limits.Value;
        var since = clock.GetUtcNow().UtcDateTime.AddMinutes(-policy.MaxProfileAgeMinutes);
        var result = new List<PipelineOffer>();
        var engine = requiresComponents ? WorkerOffers.Engine.ComponentPipeline : WorkerOffers.Engine.Pipeline;
        var selection = new WorkerOffers.Request(engine, owner, target, hourly, checkpoint);
        await foreach (var item in WorkerOffers.ReadAsync(db, since, [], selection, ct))
        {
            long ram = (long)(item.Ram * PipelineSchedule.Safety);
            if (item.ProcessLimit > 0) ram = Math.Min(ram, item.ProcessLimit);
            var device = new PipelineDevice(item.Id, ram, (long)(item.Disk * PipelineSchedule.Safety), item.Bandwidth ?? 8,
                item.Network ?? 20, item.Latency ?? 50, item.Cached != null)
                {
                    SupportsTensorSections = item.ProtocolVersion >= HardwareCapabilitiesDto.TensorProtocol,
                    SupportsGuidance = requiresComponents && item.ProtocolVersion >= HardwareCapabilitiesDto.ComponentProtocol &&
                        LiveWorkers.SupportsGuidance(item.Id)
                };
            result.Add(new(device, item.Owner == owner ? 0m : item.MinimumHourly));
        }
        return new PipelineCapacity(result, policy.OfferLimit);
    }
}
