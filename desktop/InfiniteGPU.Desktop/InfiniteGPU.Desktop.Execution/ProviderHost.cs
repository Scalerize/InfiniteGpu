using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services;

public interface IProviderIdentity
{
    Task<string> GetOrCreateIdentifierAsync(CancellationToken cancellationToken);
}

public interface IProviderHardware
{
    Task<HardwareMetricsSnapshot> CollectAsync(CancellationToken ct);
    // Called only between leases. Ordinary reads must not replace the device bound to a running job.
    Task<HardwareMetricsSnapshot> CollectOfferAsync(bool acceleratorsAllowed, CancellationToken ct) => CollectAsync(ct);
    MemoryInfosDto GetMemoryInfo();
    StorageInfosDto GetStorageInfo();
}

public interface IProviderTelemetry
{
    void TrackException(Exception exception, IDictionary<string, string>? properties);
}

public sealed record HardwareMetricsSnapshot(CpuInfosDto Cpu, GpuInfosDto Gpu, MemoryInfosDto Memory,
    NpuInfosDto? Npu, StorageInfosDto Storage, NetworkInfosDto Network, DateTimeOffset CalibratedAt)
{
    public DeviceMeasurementsDto Measurements(bool accelerators) => new()
    {
        MetricsVersion = 2, Timestamp = DateTimeOffset.UtcNow, CalibratedAt = CalibratedAt,
        CpuCores = Cpu.Cores, CpuFrequencyGhz = Cpu.FrequencyGhz, CpuGflops = Cpu.Gflops,
        GpuName = accelerators ? Gpu.Name : null, GpuVendor = accelerators ? Gpu.Vendor : null,
        GpuGflops = accelerators ? Gpu.Gflops : null,
        VideoMemoryAvailable = accelerators ? Gpu.AvailableGb : null,
        VideoMemoryBudgetGb = accelerators ? Gpu.BudgetGb : null,
        NpuName = accelerators ? Npu?.Name : null, NpuProvider = accelerators ? Npu?.Provider : null,
        NpuGflops = accelerators ? Npu?.Gflops : null,
        MemoryTotalGb = Memory.TotalGb, MemoryAvailableGb = Memory.AvailableGb,
        NetworkDownlinkMbps = Network.DownlinkMbps, NetworkUplinkMbps = Network.UplinkMbps,
        NetworkLatencyMs = Network.LatencyMs, StorageFreeGb = Storage.FreeGb, StorageTotalGb = Storage.TotalGb
    };
}
public sealed record CpuInfosDto(int Cores, double? FrequencyGhz, double? Gflops = null);
public sealed record NetworkInfosDto(double? DownlinkMbps, double? UplinkMbps, double? LatencyMs);
public sealed record StorageInfosDto(double? FreeGb, double? TotalGb);
public sealed record MemoryInfosDto(double? TotalGb, double? AvailableGb);
