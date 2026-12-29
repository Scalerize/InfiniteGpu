using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Task = System.Threading.Tasks.Task;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed record WorkerConnection(Guid Id, string ProviderId, string ConnectionId, DateTime RegisteredAtUtc = default)
{
    internal HardwareCapabilitiesDto? Capabilities { get; init; }
}

/// <summary>Device ownership comes from the signed-in user and native connection, never from a hub argument.</summary>
public sealed class WorkerRegistry(
    AppDbContext db, DispatchStore store, IOptions<DispatchOptions> options)
{
    // Each native process receives its ceiling as a signed 32-bit number of MiB.
    private const long MaximumNodeBytes = (long)int.MaxValue << 20;
    private readonly DispatchOptions _limits = options.Value;

    private sealed record Registration(Guid? ExistingId);

    private static readonly Func<AppDbContext, string, string, CancellationToken, Task<Registration?>> Lookup =
        EF.CompileAsyncQuery((AppDbContext context, string providerId, string identifier, CancellationToken ct) =>
            context.Users.Where(u => u.Id == providerId && u.IsActive)
                .Select(u => new Registration(context.Devices
                    .Where(d => d.ProviderUserId == u.Id && d.DeviceIdentifier == identifier)
                    .Select(d => (Guid?)d.Id).SingleOrDefault()))
                .SingleOrDefault());

    public async Task<bool> RememberDeviceAsync(string providerId, string identifier, DeviceOperatingSystem os, CancellationToken ct)
    {
        var owner = await Lookup(db, providerId, identifier, ct);
        if (owner is null) return false;
        if (owner.ExistingId.HasValue) return true;

        var device = new Device
        {
            ProviderUserId = providerId,
            DeviceIdentifier = identifier,
            HardwareCapabilitiesJson = JsonSerializer.Serialize(new HardwareCapabilitiesDto
            {
                OperatingSystem = os,
                DeviceKind = os == DeviceOperatingSystem.Windows ? ClientDeviceKind.Desktop : ClientDeviceKind.Phone
            }, JsonSerializerOptions.Web)
        };
        db.Devices.Add(device);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // The computing connection may have registered the same device first.
            db.Entry(device).State = EntityState.Detached;
            if ((await Lookup(db, providerId, identifier, ct))?.ExistingId is null) throw;
        }
        return true;
    }

    public async Task<WorkerConnection?> JoinAsync(string providerId, string identifier, string connectionId,
        HardwareCapabilitiesDto capabilities, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(identifier) || identifier.Length > 128 ||
            string.IsNullOrWhiteSpace(connectionId) || connectionId.Length > 128 ||
            capabilities.DeviceKind == ClientDeviceKind.Phone && (capabilities.PersonalOnly || !store.PhoneSharingEnabled) ||
            capabilities.MinimumGrossHourly is < 0 or > 10000 ||
            capabilities.PipelineRuntime?.Length > 48 ||
            capabilities.SupportsPipelines && string.IsNullOrWhiteSpace(capabilities.PipelineRuntime) ||
            capabilities.AvailableRamBytes <= 0 ||
            capabilities.TotalRamBytes < capabilities.AvailableRamBytes ||
            !ValidMetric(capabilities.MemoryBandwidthGBps) || capabilities.MemoryBandwidthGBps > 10000 ||
            capabilities.SupportsPipelines && capabilities.LanguageMemoryBytes is < 0 or > MaximumNodeBytes ||
            capabilities.SupportsLanguage && (capabilities.LanguageMemoryBytes is < 134217728 or > MaximumNodeBytes ||
                capabilities.LanguageCacheBytes is < 1048576 or > MaximumNodeBytes) ||
            capabilities.ExecutionProvider?.ToLowerInvariant() is not ("cpu" or "gpu" or "npu") ||
            !ValidMetric(capabilities.CpuEstimatedTops) || !ValidMetric(capabilities.GpuEstimatedTops) ||
            !ValidMetric(capabilities.NpuEstimatedTops) || !ValidMetric(capabilities.NetworkDownloadMbps) ||
            !ValidMetric(capabilities.NetworkUploadMbps) || !ValidMetric(capabilities.NetworkLatencyMs) ||
            capabilities.NetworkDownloadMbps > 100000 || capabilities.NetworkUploadMbps > 100000 ||
            capabilities.NetworkLatencyMs > 10000 ||
            capabilities.GpuName?.Length > 256 || capabilities.GpuVendor?.Length > 128 ||
            capabilities.NpuName?.Length > 256 || !ValidMeasurements(capabilities.Measurements) ||
            capabilities.MaxConcurrentTasks < 1 || !WorkerEngines.Valid(capabilities)) return null;

        capabilities = WorkerEngines.ApplyLimits(capabilities);
        var now = store.Now;
        var worker = Describe(providerId, identifier, connectionId, capabilities, now);
        WorkerConnection? joined;
        try { joined = await RegisterAsync(worker, ct); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // Concurrent first registration. An older request may only observe the winner, never displace it.
            joined = await RegisterAsync(worker, ct);
        }
        return joined is null ? null : joined with { Capabilities = capabilities };
    }

    private static bool ValidMetric(double? value) => !value.HasValue || value.Value >= 0 && double.IsFinite(value.Value);

    private static bool ValidMeasurements(DeviceMeasurementsDto? m) => m == null ||
        m is { MetricsVersion: 2, Timestamp: not null } &&
        m.GpuName?.Length is not > 256 && m.GpuVendor?.Length is not > 128 &&
        m.NpuName?.Length is not > 256 && m.NpuProvider?.Length is not > 128 &&
        ValidMetric(m.CpuFrequencyGhz) && ValidMetric(m.CpuGflops) && ValidMetric(m.GpuGflops) &&
        ValidMetric(m.VideoMemoryAvailable) && ValidMetric(m.VideoMemoryBudgetGb) && ValidMetric(m.NpuGflops) &&
        ValidMetric(m.MemoryTotalGb) && ValidMetric(m.MemoryAvailableGb) && ValidMetric(m.NetworkDownlinkMbps) &&
        ValidMetric(m.NetworkUplinkMbps) && ValidMetric(m.NetworkLatencyMs) &&
        ValidMetric(m.StorageFreeGb) && ValidMetric(m.StorageTotalGb);

    public async Task<bool> UpdateCapacityAsync(WorkerConnection worker, AvailableCapacityDto sample, CancellationToken ct)
    {
        if (worker.Capabilities?.DeviceKind == ClientDeviceKind.Phone && !store.PhoneSharingEnabled) return false;
        if (sample.RamBytes < 0 || sample.VideoBytes < 0 || sample.DiskBytes < 0 || !ValidMeasurements(sample.Measurements) ||
            !ValidMetric(sample.UploadMbps) || !ValidMetric(sample.DownloadMbps) || !ValidMetric(sample.ApiLatencyMs) ||
            sample.UploadMbps > 100000 || sample.DownloadMbps > 100000 || sample.ApiLatencyMs > 10000)
            return false;
        if (worker.Capabilities is not { ProtocolVersion: HardwareCapabilitiesDto.ProfileProtocol,
            Engines.Limits: not null } offer) return false;
        if (sample.RamBytes > offer.TotalRamBytes || sample.VideoBytes > offer.TotalVideoMemoryBytes ||
            sample.DiskBytes > offer.TotalDiskBytes) return false;
        var limited = WorkerEngines.ApplyLimits(offer with
        {
            AvailableRamBytes = sample.RamBytes, AvailableVideoMemoryBytes = sample.VideoBytes,
            AvailableDiskBytes = sample.DiskBytes, NetworkDownloadMbps = sample.DownloadMbps,
            NetworkUploadMbps = sample.UploadMbps
        });
        sample = sample with
        {
            RamBytes = limited.AvailableRamBytes, VideoBytes = limited.AvailableVideoMemoryBytes,
            DiskBytes = limited.AvailableDiskBytes, DownloadMbps = limited.NetworkDownloadMbps,
            UploadMbps = limited.NetworkUploadMbps
        };
        var link = EffectiveMbps(sample.DownloadMbps, sample.UploadMbps);
        // Preserve the registered dispatch capabilities without a read before each capacity update.
        var snapshot = sample.Measurements != null
            ? JsonSerializer.Serialize(offer with { Measurements = sample.Measurements }, JsonSerializerOptions.Web)
            : null;
        var now = store.Now;
        var changed = await Connected(worker).Where(d => d.Provider.IsActive && sample.RamBytes <= d.TotalRamBytes)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(d => d.AvailableRamBytes, sample.RamBytes)
                .SetProperty(d => d.AvailableVideoMemoryBytes, d => d.TotalVideoMemoryBytes >= sample.VideoBytes
                    ? sample.VideoBytes : d.TotalVideoMemoryBytes)
                .SetProperty(d => d.AvailableDiskBytes, sample.DiskBytes)
                .SetProperty(d => d.NetworkMbps, link)
                .SetProperty(d => d.NetworkLatencyMs, sample.ApiLatencyMs)
                .SetProperty(d => d.HardwareCapabilitiesJson, d => snapshot ?? d.HardwareCapabilitiesJson)
                // A report may arrive in the same clock tick as join. Every accepted report must
                // invalidate a dispatch selection that still relies on the preceding measurement.
                .SetProperty(d => d.CapabilitiesMeasuredAtUtc, d => d.CapabilitiesMeasuredAtUtc >= now
                    ? d.CapabilitiesMeasuredAtUtc.Value.AddMilliseconds(1) : now)
                .SetProperty(d => d.LastSeenAtUtc, now), ct);
        return changed == 1;
    }

    // A transfer path is only as fast as its slower measured direction.
    private static double? EffectiveMbps(double? down, double? up) =>
        down is > 0 && up is > 0 ? Math.Min(down.Value, up.Value) : null;

    private Task<WorkerConnection?> RegisterAsync(Device worker, CancellationToken ct) =>
        store.AtomicAsync<WorkerConnection>(async token =>
        {
            var owner = await Lookup(db, worker.ProviderUserId, worker.DeviceIdentifier, token);
            if (owner is null) return null;
            if (owner.ExistingId is not { } id)
            {
                db.Devices.Add(worker);
                return new WorkerConnection(worker.Id, worker.ProviderUserId, worker.LastConnectionId!, worker.LastConnectedAtUtc!.Value);
            }

            var changed = await db.Devices
                .Where(d => d.Id == id && d.ProviderUserId == worker.ProviderUserId && d.Provider.IsActive &&
                    (d.LastConnectedAtUtc == null || d.LastConnectedAtUtc <= worker.LastConnectedAtUtc))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(d => d.IsConnected, true)
                    .SetProperty(d => d.LastConnectionId, worker.LastConnectionId)
                    .SetProperty(d => d.LastConnectedAtUtc, worker.LastConnectedAtUtc)
                    .SetProperty(d => d.LastSeenAtUtc, worker.LastSeenAtUtc)
                    .SetProperty(d => d.ProtocolVersion, worker.ProtocolVersion)
                    .SetProperty(d => d.SupportsLanguage, worker.SupportsLanguage)
                    .SetProperty(d => d.LanguageMemoryBytes, worker.LanguageMemoryBytes)
                    .SetProperty(d => d.MinimumGrossHourly, worker.MinimumGrossHourly)
                    .SetProperty(d => d.PersonalOnly, worker.PersonalOnly)
                    .SetProperty(d => d.SupportsPipelines, worker.SupportsPipelines)
                    .SetProperty(d => d.PipelineRuntime, worker.PipelineRuntime)
                    .SetProperty(d => d.LanguageCacheBytes, worker.LanguageCacheBytes)
                    .SetProperty(d => d.MemoryBandwidthGBps, worker.MemoryBandwidthGBps)
                    .SetProperty(d => d.TotalRamBytes, worker.TotalRamBytes)
                    .SetProperty(d => d.AvailableRamBytes, worker.AvailableRamBytes)
                    .SetProperty(d => d.TotalVideoMemoryBytes, worker.TotalVideoMemoryBytes)
                    .SetProperty(d => d.AvailableVideoMemoryBytes, worker.AvailableVideoMemoryBytes)
                    .SetProperty(d => d.AvailableDiskBytes, worker.AvailableDiskBytes)
                    .SetProperty(d => d.ComputeTops, worker.ComputeTops)
                    .SetProperty(d => d.NetworkMbps, worker.NetworkMbps)
                    .SetProperty(d => d.NetworkLatencyMs, worker.NetworkLatencyMs)
                    .SetProperty(d => d.HasGpu, worker.HasGpu)
                    .SetProperty(d => d.HasNpu, worker.HasNpu)
                    .SetProperty(d => d.ExecutionProvider, worker.ExecutionProvider)
                    .SetProperty(d => d.MaxConcurrentTasks, worker.MaxConcurrentTasks)
                    // A change of profile can reuse a live SignalR connection within the same
                    // clock tick. Invalidate any previous selection before it acquires a lease.
                    .SetProperty(d => d.CapabilitiesMeasuredAtUtc, d => d.CapabilitiesMeasuredAtUtc >= worker.CapabilitiesMeasuredAtUtc
                        ? d.CapabilitiesMeasuredAtUtc.Value.AddMilliseconds(1) : worker.CapabilitiesMeasuredAtUtc)
                    .SetProperty(d => d.HardwareCapabilitiesJson, worker.HardwareCapabilitiesJson), token);
            return changed == 1
                ? new WorkerConnection(id, worker.ProviderUserId, worker.LastConnectionId!, worker.LastConnectedAtUtc!.Value)
                : null;
        }, ct);

    private Device Describe(string provider, string identifier, string connection, HardwareCapabilitiesDto input, DateTime now)
    {
        var video = input.TotalVideoMemoryBytes;
        var disk = input.AvailableDiskBytes;
        var tops = input.ExecutionProvider!.ToLowerInvariant() switch
        {
            "gpu" => input.GpuEstimatedTops,
            "npu" => input.NpuEstimatedTops,
            _ => input.CpuEstimatedTops
        };
        var bandwidth = EffectiveMbps(input.NetworkDownloadMbps, input.NetworkUploadMbps);
        bool permitsAccelerators = input.Engines is { OnnxInference: true, AcceleratorsAllowed: true } ||
            input.AutomaticOnnx && input.Engines is { PortableRegions: true, AcceleratorsAllowed: true };
        return new Device
        {
            ProviderUserId = provider, DeviceIdentifier = identifier, LastConnectionId = connection,
            LastConnectedAtUtc = now, LastSeenAtUtc = now, IsConnected = true, ProtocolVersion = input.ProtocolVersion,
            SupportsLanguage = input.SupportsLanguage,
            LanguageMemoryBytes = input.SupportsLanguage || input.SupportsPipelines
                ? Math.Min(input.TotalRamBytes, input.LanguageMemoryBytes) : 0,
            PersonalOnly = input.PersonalOnly, MinimumGrossHourly = input.MinimumGrossHourly, SupportsPipelines = input.SupportsPipelines,
            PipelineRuntime = input.PipelineRuntime,
            LanguageCacheBytes = input.SupportsLanguage ? input.LanguageCacheBytes : 0,
            MemoryBandwidthGBps = input.MemoryBandwidthGBps,
            CapabilitiesMeasuredAtUtc = now, TotalRamBytes = input.TotalRamBytes,
            AvailableRamBytes = input.AvailableRamBytes, TotalVideoMemoryBytes = video,
            AvailableVideoMemoryBytes = Math.Clamp(input.AvailableVideoMemoryBytes, 0, video),
            AvailableDiskBytes = disk, ComputeTops = tops,
            NetworkMbps = bandwidth > 0 ? bandwidth : null, NetworkLatencyMs = input.NetworkLatencyMs >= 0 ? input.NetworkLatencyMs : null,
            HasGpu = permitsAccelerators && input.Engines!.GpuVerified,
            HasNpu = permitsAccelerators && input.NpuVerified,
            ExecutionProvider = input.ExecutionProvider!.ToLowerInvariant(),
            MaxConcurrentTasks = Math.Min(input.MaxConcurrentTasks, _limits.MaxParallelPerDevice),
            HardwareCapabilitiesJson = JsonSerializer.Serialize(input, JsonSerializerOptions.Web)
        };
    }

    internal async Task<int> DisconnectDisabledPhonesAsync(CancellationToken ct)
    {
        if (store.PhoneSharingEnabled) return 0;
        var phones = Application.LiveWorkers.Phones(_limits.BatchSize);
        foreach (var phone in phones)
        {
            if (store.PhoneSharingEnabled) break;
            // Keep the connection available for a later sweep if SQL fails. Both the database
            // and LiveWorkers compare the connection identity, preserving a concurrent rejoin.
            await DisconnectAsync(phone, ct);
            Application.LiveWorkers.Remove(phone);
        }
        return phones.Length;
    }

    public async Task<bool> DisconnectAsync(WorkerConnection worker, CancellationToken ct)
    {
        var disconnected = await store.AtomicAsync<WorkerConnection>(async token =>
        {
            var now = store.Now;
            var changed = await Connected(worker).ExecuteUpdateAsync(setters => setters
                .SetProperty(d => d.IsConnected, false)
                .SetProperty(d => d.LastConnectionId, (string?)null)
                .SetProperty(d => d.LastDisconnectedAtUtc, now)
                .SetProperty(d => d.LastSeenAtUtc, now), token);
            if (changed != 1) return null;

            // Allow one reconnect window. A late disconnect from a previous connection cannot revoke
            // the new connection's lease because the device update above checks LastConnectionId.
            var deadline = now.AddSeconds(Math.Min(_limits.LeaseSeconds, _limits.SweepSeconds * 2));
            await db.ExecutionLeases.Where(l => l.DeviceId == worker.Id && l.ProviderUserId == worker.ProviderId &&
                    l.ReleasedAtUtc == null && l.ExpiresAtUtc > deadline)
                .ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ExpiresAtUtc, deadline), token);
            await db.Subtasks.Where(s => s.DeviceId == worker.Id && s.AssignedProviderId == worker.ProviderId &&
                    (s.Status == SubtaskStatus.Assigned || s.Status == SubtaskStatus.Executing) &&
                    s.NextHeartbeatDueAtUtc > deadline)
                .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.NextHeartbeatDueAtUtc, deadline), token);
            return worker;
        }, ct);
        return disconnected is not null;
    }

    public async Task<bool> ReplaceCachedModelsAsync(WorkerConnection worker, IReadOnlyList<string> models,
        CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var distinct = models.Where(IsSafeCacheKey).Where(seen.Add)
            .Take(_limits.CacheEntries).ToArray();
        var result = await store.AtomicAsync<WorkerConnection>(async token =>
        {
            var now = store.Now;
            var changed = await Connected(worker).ExecuteUpdateAsync(
                setters => setters.SetProperty(d => d.LastSeenAtUtc, now), token);
            if (changed != 1) return null;

            await db.DeviceModelCaches.Where(m => m.DeviceId == worker.Id).ExecuteDeleteAsync(token);
            // Inventory is most recent first. Preserve its order at datetime2 precision:
            // an older whole-layer entry must not hide a warm tensor slice on the same revision.
            db.DeviceModelCaches.AddRange(distinct.Select((model, rank) => new DeviceModelCache
            {
                DeviceId = worker.Id, ModelUrl = model, CachedAtUtc = now, LastAccessedAtUtc = now.AddTicks(-rank)
            }));
            return worker;
        }, ct);
        return result is not null;
    }

    private IQueryable<Device> Connected(WorkerConnection worker) =>
        db.Devices.Where(d => d.Id == worker.Id && d.ProviderUserId == worker.ProviderId &&
            d.LastConnectionId == worker.ConnectionId && d.IsConnected);

    private static bool IsSafeCacheKey(string? model)
    {
        // DeviceId + nvarchar URL is a SQL Server index key. Signed links are not cache identities.
        if (string.IsNullOrWhiteSpace(model) || model.Length > 800) return false;
        if (model.StartsWith(ArtifactReference.Path + "?", StringComparison.Ordinal))
        {
            return ArtifactReference.TryParse(model, out var file) &&
                file.FileType is TaskUploadFileType.PlanStage or TaskUploadFileType.Model;
        }
        if (model.StartsWith("https://huggingface.co/", StringComparison.Ordinal) &&
            Uri.TryCreate(model, UriKind.Absolute, out var hf) && hf.Query == "" &&
            (hf.Fragment.StartsWith("#layers-", StringComparison.Ordinal) ||
             hf.Fragment.StartsWith(LanguageStageDto.TensorMarker, StringComparison.Ordinal)) &&
            hf.Fragment.AsSpan(8).IndexOfAnyExcept("0123456789-") == -1) return true;
        return Uri.TryCreate(model, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
    }
}
