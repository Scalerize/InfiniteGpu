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
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services;

public sealed class HardwareMetricsService(HttpClient http, ExecutionSettings settings, TransferMetrics transfers) : IProviderHardware
{
    private readonly SemaphoreSlim _calibration = new(1, 1);
    private readonly AcceleratorSelection _devices = AcceleratorSelection.For(settings, settings.DirectMlAdapterIndex);
    private CpuInfosDto _cpu = new(0, null);
    private DateTimeOffset _measured;
    private DateTimeOffset _lastPing;
    private double? _latency;
    private const double Gib = 1073741824d;

    public Task<HardwareMetricsSnapshot> CollectAsync(CancellationToken ct = default) =>
        Task.Run(() => CollectCoreAsync(null, ct), ct);

    public Task<HardwareMetricsSnapshot> CollectOfferAsync(bool acceleratorsAllowed, CancellationToken ct) =>
        Task.Run(() => CollectCoreAsync(acceleratorsAllowed, ct), ct);

    private async Task<HardwareMetricsSnapshot> CollectCoreAsync(bool? offerAccelerators, CancellationToken ct)
    {
        await _calibration.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A dashboard read may await the shared startup scan. Only a consenting, idle provider
            // can trigger another scan. CPU-only offers never need to wait for a driver.
            if (offerAccelerators != false)
                await _devices.InitializeAsync().WaitAsync(ct).ConfigureAwait(false);
            if (offerAccelerators == true) await _devices.RefreshIfDueAsync(ct).ConfigureAwait(false);
            if (DateTimeOffset.UtcNow - _measured >= TimeSpan.FromMinutes(15))
            {
                _cpu = Cpu() with { Gflops = ComputeCalibration.Measure(null, ct) };
                _measured = DateTimeOffset.UtcNow;
            }
            if (DateTimeOffset.UtcNow - _lastPing >= TimeSpan.FromSeconds(55))
            {
                _latency = await MeasureLatencyAsync(ct).ConfigureAwait(false);
                _lastPing = DateTimeOffset.UtcNow;
            }
            var speed = transfers.Read();
            var measured = offerAccelerators != false && _devices.CalibratedAt > _measured
                ? _devices.CalibratedAt : _measured;
            return new(_cpu, offerAccelerators == false ? new() : _devices.GpuMetrics(), GetMemoryInfo(),
                offerAccelerators == false ? null : _devices.NpuMetrics(), GetStorageInfo(),
                new(speed.DownloadMbps, speed.UploadMbps, _latency), measured);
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

    public StorageInfosDto GetStorageInfo()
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
