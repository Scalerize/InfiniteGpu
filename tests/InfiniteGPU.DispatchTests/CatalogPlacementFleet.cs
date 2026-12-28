using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // Simulate only device advertisements. The registry, offer window, SQL reservations
    // and cancellation all use the same local API services as a native connection.
    private sealed class CatalogPlacementFleet(IServiceProvider services, RunTarget target, string checkpoint,
        decimal hourly, bool components, CancellationToken ct) : IAsyncDisposable
    {
        private readonly WorkerRegistry _registry = services.GetRequiredService<WorkerRegistry>();
        private readonly List<WorkerConnection> _online = [];
        private readonly List<Guid> _excluded = [];
        private readonly List<WorkerConnection> _eligible = [];
        internal TaskAssignmentService Dispatch { get; } = services.GetRequiredService<TaskAssignmentService>();
        internal IWaitingInference Queue { get; } = services.GetRequiredService<IWaitingInference>();

        private async Task<WorkerConnection> JoinAsync(string owner, int total, int free, bool personal,
            decimal minimum, bool pipelines = true)
        {
            long available = free * GiB;
            var profile = Hardware(available: available) with
            {
                SupportsPipelines = pipelines, PipelineRuntime = pipelines ? PipelineBundle.Runtime : null,
                Engines = Present(Hardware().Engines) with { Limits = new(total * GiB, 0, 512 * GiB, null) },
                TotalRamBytes = total * GiB, LanguageMemoryBytes = available, MemoryBandwidthGBps = 35,
                TotalVideoMemoryBytes = 0, AvailableVideoMemoryBytes = 0,
                TotalDiskBytes = 512 * GiB, AvailableDiskBytes = 128 * GiB,
                PersonalOnly = personal, MinimumGrossHourly = minimum
            };
            string name = $"catalog-{Guid.NewGuid():N}";
            var pc = Present(await _registry.JoinAsync(owner, name, name, profile, ct));
            _online.Add(pc);
            LiveWorkers.Register(pc);
            Require(pc.Capabilities?.ProtocolVersion == HardwareCapabilitiesDto.ProfileProtocol && LiveWorkers.IsCurrent(pc));
            return pc;
        }

        internal async Task AddExcludedAsync()
        {
            // These have ample capacity, but violate destination, price or runtime respectively.
            string wrong = target == RunTarget.Network ? Requester : Other;
            _excluded.Add((await JoinAsync(wrong, 96, 88, target == RunTarget.Mixed, 0m)).Id);
            _excluded.Add((await JoinAsync(Other, 96, 88, false, hourly + 1m)).Id);
            if (components)
                _excluded.Add((await JoinAsync(target == RunTarget.Personal ? Requester : Provider,
                    96, 88, false, 0m, pipelines: false)).Id);
        }

        internal async Task AddAsync(int total, int free)
        {
            bool own = target == RunTarget.Personal || target == RunTarget.Mixed && _eligible.Count % 2 == 0;
            _eligible.Add(await JoinAsync(own ? Requester : Provider, total, free, own, own ? 0m : hourly));
        }

        internal async Task RemoveOnlyAsync()
        {
            var pc = _eligible.Single();
            await DisconnectAsync(pc);
            _eligible.Clear();
            _online.Remove(pc);
        }

        internal async Task<PipelineDevice[]> OffersAsync()
        {
            var capacity = await services.GetRequiredService<IPipelineCapacityReader>()
                .ReadAsync(Requester, target, hourly, checkpoint, ct, components);
            var offers = capacity.Devices(hourly);
            Require(offers.Length == _eligible.Count && offers.Select(o => o.Id).ToHashSet()
                .SetEquals(_eligible.Select(pc => pc.Id)));
            foreach (var device in offers)
            {
                var pc = Device(device.Id);
                var profile = Present(pc.Capabilities);
                Require(profile is { ProtocolVersion: HardwareCapabilitiesDto.ProfileProtocol, SupportsPipelines: true } &&
                    profile.KernelRuntime == KernelRuntimeDto.Current &&
                    device.MemoryBytes == (long)(profile.AvailableRamBytes * PipelineSchedule.Safety) &&
                    device.DiskBytes == (long)(profile.AvailableDiskBytes * PipelineSchedule.Safety));
            }
            return offers;
        }

        internal WorkerConnection Device(Guid id) => _eligible.Single(pc => pc.Id == id);
        internal string Summary => string.Join(", ", _eligible.GroupBy(pc => (pc.ProviderId,
                Total: Present(pc.Capabilities).TotalRamBytes / GiB, Free: Present(pc.Capabilities).AvailableRamBytes / GiB))
            .Select(g => $"{g.Count()}x{g.Key.Total}GiB ({g.Key.Free}GiB free, {(g.Key.ProviderId == Requester ? "own" : "shared")})"));

        internal async Task RejectExcludedAsync() =>
            Require((await Dispatch.ReserveBatchAsync(_excluded.ToArray(), ct)).Count == 0);

        private async Task DisconnectAsync(WorkerConnection pc)
        {
            Require(LiveWorkers.Remove(pc));
            Require(await _registry.DisconnectAsync(pc, ct));
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var pc in _online) await DisconnectAsync(pc);
            Require(LiveWorkers.Count == 0);
        }
    }
}
