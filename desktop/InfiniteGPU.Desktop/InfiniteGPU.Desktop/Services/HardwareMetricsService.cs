using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services;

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

public sealed class HardwareMetricsService(HttpClient http, ExecutionSettings settings, TransferMetrics transfers)
{
    private readonly SemaphoreSlim _calibration = new(1, 1);
    private readonly AcceleratorSelection _devices = AcceleratorSelection.For(settings);
    private CpuInfosDto _cpu = new(0, null);
    private DateTimeOffset _measured;
    private DateTimeOffset _lastPing;
    private double? _latency;
    private const double Gib = 1073741824d;

    public Task<HardwareMetricsSnapshot> CollectAsync(CancellationToken ct = default) =>
        Task.Run(() => CollectCoreAsync(ct), ct);

    private async Task<HardwareMetricsSnapshot> CollectCoreAsync(CancellationToken ct)
    {
        await _calibration.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _devices.InitializeAsync().WaitAsync(ct).ConfigureAwait(false);
            if (DateTimeOffset.UtcNow - _measured >= TimeSpan.FromMinutes(15))
            {
                _cpu = Cpu() with { Gflops = ComputeCalibration.Measure(null, ct) };
                _devices.RefreshIfDue(ct);
                _measured = DateTimeOffset.UtcNow;
            }
            if (DateTimeOffset.UtcNow - _lastPing >= TimeSpan.FromSeconds(55))
            {
                _latency = await MeasureLatencyAsync(ct).ConfigureAwait(false);
                _lastPing = DateTimeOffset.UtcNow;
            }
            var speed = transfers.Read();
            return new(_cpu, _devices.GpuMetrics(), GetMemoryInfo(), _devices.NpuMetrics(), GetStorageInfo(),
                new(speed.DownloadMbps, speed.UploadMbps, _latency), _measured);
        }
        finally { _calibration.Release(); }
    }

    private async Task<double?> MeasureLatencyAsync(CancellationToken ct)
    {
        if (http.BaseAddress == null) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, "/api/tasks/network-stats");
            long started = Stopwatch.GetTimestamp();
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token)
                .ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.NoContent
                ? Stopwatch.GetElapsedTime(started).TotalMilliseconds : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (HttpRequestException) { return null; }
    }

    private static CpuInfosDto Cpu()
    {
        try
        {
            using var search = new ManagementObjectSearcher("SELECT NumberOfCores, MaxClockSpeed FROM Win32_Processor");
            using var results = search.Get();
            int cores = 0, mhz = 0;
            foreach (var item in results.Cast<ManagementObject>())
            {
                using (item)
                {
                    cores += Convert.ToInt32(item["NumberOfCores"]);
                    mhz = Math.Max(mhz, Convert.ToInt32(item["MaxClockSpeed"]));
                }
            }
            return new(cores, mhz > 0 ? mhz / 1000d : null);
        }
        catch (Exception ex) when (IsWmiError(ex)) { return new(0, null); }
    }

    private static bool IsWmiError(Exception e) => e is ManagementException or UnauthorizedAccessException or
        COMException or InvalidOperationException or PlatformNotSupportedException;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Size, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile;
        public ulong TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    public MemoryInfosDto GetMemoryInfo()
    {
        var info = new MemoryStatus { Size = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref info)
            ? new(info.TotalPhysical / Gib, info.AvailablePhysical / Gib) : new(null, null);
    }

    internal static StorageInfosDto GetStorageInfo()
    {
        try
        {
            var root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            if (string.IsNullOrEmpty(root)) return new(null, null);
            var target = new DriveInfo(root);
            return new(target.AvailableFreeSpace / Gib, target.TotalSize / Gib);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(null, null); }
    }
}
