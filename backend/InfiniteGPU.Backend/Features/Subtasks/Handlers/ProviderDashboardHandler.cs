using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Dispatch;
using InfiniteGPU.Backend.Features.Dispatch.Infrastructure;
using InfiniteGPU.Backend.Features.Subtasks.Queries;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Subtasks.Handlers;

public sealed class ProviderDashboardHandler(AppDbContext db, TimeProvider clock, IOptions<DispatchOptions> options)
{
    public async Task<ProviderDevicesPage> DevicesAsync(string owner, string? identifier, Guid? after, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var limit = options.Value.PageSize;
        var items = new List<ProviderDevice>();
        await foreach (var row in ProviderListings.Devices(db, owner, identifier, after, limit + 1, now.AddDays(-1), now)
                           .WithCancellation(ct))
        {
            if (items.Count == limit) return new(items, items[^1].Id);
            var hardware = ReadHardware(row.Capabilities);
            // Existing clients interpret Connected as publicly sharing. Only expose live
            // personal connections to the account's own request picker.
            items.Add(new ProviderDevice(row.Id, row.DisplayName, row.IsCurrent, row.Connected && !row.PersonalOnly, row.Busy,
                row.LastSeenAtUtc, row.CompletedLast24Hours, ReadMeasurements(hardware), row.Connected && row.PersonalOnly,
                hardware?.DeviceKind ?? ClientDeviceKind.Desktop, hardware?.OperatingSystem ?? DeviceOperatingSystem.Windows));
        }
        return new(items, null);
    }

    public async Task<IReadOnlyList<ProviderHistoryItem>> HistoryAsync(string owner, Guid? device, bool? personal,
        DateTime? before, Guid? cursor, int? take, CancellationToken ct) =>
        await DispatchQueries.CollectAsync(ProviderListings.History(db, owner, device, personal, before,
            cursor ?? Guid.Empty, Math.Clamp(take ?? options.Value.PageSize, 1, options.Value.PageSize)), ct);

    private static HardwareCapabilitiesDto? ReadHardware(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<HardwareCapabilitiesDto>(json, JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
    }

    private static DeviceMeasurementsDto? ReadMeasurements(HardwareCapabilitiesDto? hardware)
    {
        if (hardware == null) return null;
        var verified = hardware.NpuVerified && !string.IsNullOrWhiteSpace(hardware.NpuName);
        if (hardware.Measurements is { } sample)
        {
            verified &= string.Equals(sample.NpuName, hardware.NpuName, StringComparison.Ordinal);
            return sample.NpuVerified == verified ? sample : sample with { NpuVerified = verified };
        }

        // Older workers reported sharing limits, not the physical core count or free RAM/disk.
        // Never present a configured limit as a hardware measurement.
        const double gib = 1L << 30;
        return new DeviceMeasurementsDto
        {
            MetricsVersion = 2,
            GpuName = hardware.GpuName, GpuVendor = hardware.GpuVendor,
            NpuName = hardware.NpuName, NpuVerified = verified,
            VideoMemoryBudgetGb = hardware.TotalVideoMemoryBytes > 0 ? hardware.TotalVideoMemoryBytes / gib : null,
            VideoMemoryAvailable = hardware.TotalVideoMemoryBytes > 0 ? hardware.AvailableVideoMemoryBytes / gib : null,
            MemoryTotalGb = hardware.TotalRamBytes > 0 ? hardware.TotalRamBytes / gib : null,
            StorageTotalGb = hardware.TotalDiskBytes > 0 ? hardware.TotalDiskBytes / gib : null,
            NetworkDownlinkMbps = hardware.NetworkDownloadMbps, NetworkUplinkMbps = hardware.NetworkUploadMbps,
            NetworkLatencyMs = hardware.NetworkLatencyMs
        };
    }
}
