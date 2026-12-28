using System.Threading.Channels;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace InfiniteGPU.MobileProvider;

internal interface IRegionWorker
{
    Task RunAsync(Func<ShareSettings> preferences, Action connected, Action completed, CancellationToken ct);
}

/// <summary>One non-reconnecting v6 connection. Losing the connection invalidates all its leases.</summary>
internal sealed class RegionWorker(Uri api, string storageHost, string account, string device, string credential,
    Func<PhoneResources> resources, IKernelHost kernelHost, Func<HttpClient>? createClient = null,
    TimeSpan? reportPeriod = null, TransferMetrics? transfers = null) : IRegionWorker
{
    private readonly TransferMetrics _transfers = transfers ?? new();

    public async Task RunAsync(Func<ShareSettings> preferences, Action connected, Action completed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Every registration is tied to a freshly verified engine, including reconnects after suspension.
        await using var kernel = await kernelHost.OpenAsync(ct).ConfigureAwait(false);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct, kernel.Disconnected);
        var token = session.Token;
        if (!await PortableExecution.ProbeAsync(kernel, token).ConfigureAwait(false))
            throw new InvalidOperationException("The private phone engine is unavailable.");
        token.ThrowIfCancellationRequested();
        bool logicalPhases = await PortableExecution.ProbePhasesAsync(kernel, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var settings = preferences();
        var initial = await ReadResourcesAsync(settings, idle: true).ConfigureAwait(false);
        var offer = CurrentOffer(initial, settings);
        using var idle = new SemaphoreSlim(1, 1);
        int outstanding = 0;
        var uri = new Uri(api, "/taskhub?deviceIdentifier=" + Uri.EscapeDataString(device));
        await using var hub = new HubConnectionBuilder()
            .WithUrl(uri, options =>
            {
                options.SkipNegotiation = true;
                options.Transports = HttpTransportType.WebSockets;
                options.AccessTokenProvider = () => Task.FromResult<string?>(credential);
                options.ApplicationMaxBufferSize = 512 << 10;
                options.TransportMaxBufferSize = 512 << 10;
            })
            .AddJsonProtocol(options => options.PayloadSerializerOptions.TypeInfoResolver = ProviderJson.Default)
            .Build();
        var pending = Channel.CreateBounded<RegionLease>(new BoundedChannelOptions(1) { SingleReader = true });
        var seen = new RecentLeases();
        var deliveries = new Lock();
        hub.Closed += Closed;
        Task Closed(Exception? _) => token.IsCancellationRequested ? Task.CompletedTask : session.CancelAsync();
        using var registration = hub.On<RegionLease>(nameof(ITaskHubClient.OnExecutionRequested), lease =>
        {
            if (token.IsCancellationRequested) return;
            lock (deliveries)
            {
                if (lease != null && !seen.Add(lease.LeaseId)) return;
                Interlocked.Increment(ref outstanding);
                if (lease == null || !pending.Writer.TryWrite(lease)) session.Cancel();
            }
        });
        using var http = createClient?.Invoke() ?? MobileArtifacts.CreateClient(api);
        var monitor = Task.CompletedTask;
        try
        {
            using var start = CancellationTokenSource.CreateLinkedTokenSource(token);
            start.CancelAfter(TimeSpan.FromSeconds(20));
            await hub.StartAsync(start.Token).ConfigureAwait(false);
            await hub.InvokeAsync(nameof(ITaskHub.JoinProfiledTasks), offer, start.Token).ConfigureAwait(false);
            connected();
            monitor = MonitorAsync();

            await foreach (var lease in pending.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                await idle.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var sample = await ReadResourcesAsync(settings, idle: false).ConfigureAwait(false);
                    var live = Intersect(offer, CurrentOffer(sample, settings));
                    PortableExecution.Authorize(lease, account, live);
                    await ExecuteOneAsync(hub, http, kernel, sample, lease, live, completed, token).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref outstanding);
                    idle.Release();
                }
            }
        }
        finally
        {
            hub.Closed -= Closed;
            pending.Writer.TryComplete();
            await session.CancelAsync().ConfigureAwait(false);
            try { await monitor.ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        ValueTask<PhoneResources> ReadResourcesAsync(ShareSettings options, bool idle)
        {
            var sample = resources();
            return kernel.Qualification?.RestrictAsync(sample, options, idle, token) ?? ValueTask.FromResult(sample);
        }

        HardwareCapabilitiesDto CurrentOffer(PhoneResources sample, ShareSettings preferences) =>
            sample.Offer(preferences, _transfers.Read()) with { LogicalRegionPhases = logicalPhases };

        async Task MonitorAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(reportPeriod ?? TimeSpan.FromSeconds(20));
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    if (hub.State != HubConnectionState.Connected || !idle.Wait(0)) continue;
                    try
                    {
                        if (Volatile.Read(ref outstanding) != 0) continue;
                        var next = preferences();
                        var current = await ReadResourcesAsync(next, idle: true).ConfigureAwait(false);
                        var latest = CurrentOffer(current, next);
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        timeout.CancelAfter(TimeSpan.FromSeconds(10));
                        if (NeedsRegistration(offer, latest))
                        {
                            // Capacity reports do not update a server's engine inventory. Keep this connection,
                            // the set of seen leases and the owner's active consent intact during renewal.
                            await hub.InvokeAsync(nameof(ITaskHub.JoinProfiledTasks), latest, timeout.Token).ConfigureAwait(false);
                            settings = next;
                            offer = latest;
                        }
                        else
                        {
                            var capacity = new AvailableCapacityDto(latest.AvailableRamBytes, latest.AvailableVideoMemoryBytes,
                                latest.AvailableDiskBytes, latest.NetworkDownloadMbps, latest.NetworkUploadMbps,
                                latest.NetworkLatencyMs) { Measurements = latest.Measurements };
                            await hub.InvokeAsync(nameof(ITaskHub.ReportCapacity), capacity, timeout.Token).ConfigureAwait(false);
                        }
                    }
                    finally { idle.Release(); }
                }
            }
            finally { await session.CancelAsync().ConfigureAwait(false); }
        }
    }

    // Suppress repeated notifications without imposing a job limit on an always-on connection.
    // Older IDs must still pass the server's ReportLeaseProgress check before any download.
    internal sealed class RecentLeases
    {
        private const int Capacity = 4096;
        private readonly HashSet<Guid> _known = [];
        private readonly Queue<Guid> _order = new();

        // The arrival callback serializes access with the pending channel.
        internal bool Add(Guid id)
        {
            if (!_known.Add(id)) return false;
            if (_order.Count == Capacity) _known.Remove(_order.Dequeue());
            _order.Enqueue(id);
            return true;
        }
    }

    internal static bool NeedsRegistration(HardwareCapabilitiesDto current, HardwareCapabilitiesDto next) =>
        current.Engines != next.Engines || current.AutomaticOnnx != next.AutomaticOnnx ||
        current.LogicalRegionPhases != next.LogicalRegionPhases ||
        current.DirectRegions != next.DirectRegions || current.CpuCoreCount != next.CpuCoreCount ||
        current.MinimumGrossHourly != next.MinimumGrossHourly || current.ExecutionProvider != next.ExecutionProvider ||
        current.CpuEstimatedTops != next.CpuEstimatedTops || current.GpuEstimatedTops != next.GpuEstimatedTops ||
        current.NpuEstimatedTops != next.NpuEstimatedTops || current.NpuVerified != next.NpuVerified ||
        current.GpuName != next.GpuName || current.NpuName != next.NpuName;

    internal static HardwareCapabilitiesDto Intersect(HardwareCapabilitiesDto registered, HardwareCapabilitiesDto live) =>
        live with
        {
            LogicalRegionPhases = registered.LogicalRegionPhases && live.LogicalRegionPhases,
            DirectRegions = registered.DirectRegions && live.DirectRegions,
            AutomaticOnnx = registered.AutomaticOnnx && live.AutomaticOnnx,
            NpuVerified = registered.NpuVerified && live.NpuVerified,
            Engines = live.Engines! with
            {
                GpuVerified = registered.Engines?.GpuVerified == true && live.Engines.GpuVerified,
                AcceleratorsAllowed = registered.Engines?.AcceleratorsAllowed == true && live.Engines.AcceleratorsAllowed == true
            },
            AvailableVideoMemoryBytes = Math.Min(registered.AvailableVideoMemoryBytes, live.AvailableVideoMemoryBytes)
        };

    private async Task ExecuteOneAsync(HubConnection hub, HttpClient http, IKernelChannel kernel,
        PhoneResources sample, RegionLease lease,
        HardwareCapabilitiesDto offer, Action completed, CancellationToken session)
    {
        using var job = CancellationTokenSource.CreateLinkedTokenSource(session);
        var remaining = lease.Subtask.ExecutionSpec.RegionReuse.Remaining(DateTimeOffset.UtcNow);
        var limit = TimeSpan.FromMinutes(2);
        job.CancelAfter(remaining < limit ? remaining : limit);
        Guid id = lease.Subtask.Id;
        await hub.InvokeAsync(nameof(ITaskHub.ReportLeaseProgress), id, lease.LeaseId, 5, job.Token).ConfigureAwait(false);
        using var pulse = CancellationTokenSource.CreateLinkedTokenSource(job.Token);
        var monitor = PulseAsync();
        SubmitResultDto? result;
        try
        {
            var path = sample.DirectPath;
            using var direct = offer.DirectRegions && path.Available && PhoneDirect.Available
                ? new PhoneDirect(hub, lease, () => path.Permits(resources()), path.PublicAddress) : null;
            var execution = new PortableExecution(new MobileArtifacts(http, credential, storageHost, direct, _transfers), kernel, sample.Acceleration);
            result = await execution.ExecuteAsync(lease, account, offer, job.Token).ConfigureAwait(false);
            if (direct != null) await direct.FinishAsync(job.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!job.IsCancellationRequested)
        {
            // No exception text, URLs, credentials or tensor contents may enter a remote error report.
            result = null;
        }
        finally
        {
            await pulse.CancelAsync().ConfigureAwait(false);
            try { await monitor.ConfigureAwait(false); }
            catch (OperationCanceledException) when (pulse.IsCancellationRequested) { }
        }

        job.Token.ThrowIfCancellationRequested();
        if (result != null)
        {
            await hub.InvokeAsync(nameof(ITaskHub.SubmitResult), result, job.Token).ConfigureAwait(false);
            completed();
        }
        else
        {
            await hub.InvokeAsync(nameof(ITaskHub.FailedResult), new FailedResultDto
            {
                SubtaskId = id, LeaseId = lease.LeaseId, FailedAtUtc = DateTimeOffset.UtcNow,
                Error = "The phone could not complete this region."
            }, job.Token).ConfigureAwait(false);
        }

        async Task PulseAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(8));
                while (await timer.WaitForNextTickAsync(pulse.Token).ConfigureAwait(false))
                    await hub.InvokeAsync(nameof(ITaskHub.ReportLeaseProgress), id, lease.LeaseId, 5, pulse.Token)
                        .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (pulse.IsCancellationRequested) { }
            catch
            {
                await job.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
    }
}
