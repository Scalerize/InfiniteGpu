using System.Net;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Desktop.Services;

if (args is ["--offers"])
{
    await ProviderRefreshChecks.RunAsync();
    return;
}

if (args is ["--signed-release", var folder, var current])
{
    await UpdateChecks.SignedReleaseAsync(folder, Version.Parse(current));
    return;
}

if (args is ["--cache"])
{
    await CacheChecks.VerifyAsync(default);
    return;
}

if (args is ["--media-files"])
{
    await ArtifactChecks.MediaAsync(default);
    return;
}

SignupLinkChecks.Run();
if (args is ["--signup"]) return;

if (args is ["--artifacts"])
{
    await ArtifactChecks.RunAsync();
    return;
}

if (args.Contains("--updates") || args.Contains("--attachment"))
{
    await UpdateChecks.RunAsync(OperatingSystem.IsWindows() || args.Contains("--attachment"));
    return;
}

var settings = ExecutionSettings.Load();
SharingChecks.Run(settings);
if (args is ["--sharing"]) return;
var handler = new Stub();
using var http = new HttpClient(handler) { BaseAddress = new Uri("https://loopback.invalid") };
var timer = new Clock();
var transfers = new TransferMetrics(timer);
var hardware = new HardwareMetricsService(http, settings, transfers);
using var control = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await CacheChecks.VerifyAsync(control.Token);
var first = await hardware.CollectAsync(control.Token);
var display = first.Measurements(true);
var cpuOnly = first.Measurements(false);
if (display.MetricsVersion != 2 || display.Timestamp == null || display.CalibratedAt != first.CalibratedAt ||
    display.CpuCores != first.Cpu.Cores || display.CpuFrequencyGhz != first.Cpu.FrequencyGhz ||
    display.CpuGflops != first.Cpu.Gflops || display.GpuName != first.Gpu.Name || display.GpuVendor != first.Gpu.Vendor ||
    display.VideoMemoryAvailable != first.Gpu.AvailableGb || display.VideoMemoryBudgetGb != first.Gpu.BudgetGb ||
    display.GpuGflops != first.Gpu.Gflops || display.NpuProvider != first.Npu?.Provider ||
    display.NpuName != first.Npu?.Name || display.NpuGflops != first.Npu?.Gflops ||
    display.MemoryAvailableGb != first.Memory.AvailableGb || display.MemoryTotalGb != first.Memory.TotalGb ||
    display.StorageFreeGb != first.Storage.FreeGb || display.StorageTotalGb != first.Storage.TotalGb ||
    display.NetworkLatencyMs != first.Network.LatencyMs || display.NetworkDownlinkMbps != first.Network.DownlinkMbps ||
    display.NetworkUplinkMbps != first.Network.UplinkMbps || cpuOnly.GpuName != null || cpuOnly.GpuVendor != null ||
    cpuOnly.GpuGflops != null || cpuOnly.VideoMemoryBudgetGb != null || cpuOnly.VideoMemoryAvailable != null ||
    cpuOnly.NpuProvider != null || cpuOnly.NpuName != null || cpuOnly.NpuGflops != null)
    throw new Exception("Invalid dashboard snapshot.");
Console.WriteLine("PASS dashboard hardware readings and accelerator opt-out.");
Console.WriteLine($"PASS system CPU {first.Cpu.Cores}, {first.Cpu.FrequencyGhz:F2} GHz, {first.Cpu.Gflops:F2} GFLOP/s, " +
    $"memory {first.Memory.AvailableGb:F2} / {first.Memory.TotalGb:F2} GiB.");
Console.WriteLine($"GPU {first.Gpu.Name}, FP32 {first.Gpu.Gflops:F2} GFLOP/s, budget {first.Gpu.AvailableGb:F2} / {first.Gpu.BudgetGb:F2} GiB.");
if (first.Cpu.Gflops is not > 0 || first.Memory.AvailableGb is not > 0 || first.Network.LatencyMs is not > 0 ||
    first.Network.DownlinkMbps != null || first.Network.UplinkMbps != null) throw new Exception("Unavailable metrics.");
if (args.Contains("--require-gpu") && (first.Gpu.Gflops is not > 0 || first.Gpu.AvailableGb is not > 0))
    throw new Exception("DirectML calibration failed.");
transfers.Record(false, 128, TimeSpan.FromSeconds(1));
transfers.Record(false, 2_000_000, TimeSpan.FromSeconds(1));
transfers.Record(false, 3_000_000, TimeSpan.FromSeconds(1));
transfers.Record(false, 2_000_000, TimeSpan.Zero);
transfers.Record(true, 1_000_000, TimeSpan.FromSeconds(1));
var other = await hardware.CollectAsync(control.Token);
if (other.CalibratedAt != first.CalibratedAt || handler.Calls != 1 || other.Network.DownlinkMbps != 20 ||
    other.Network.UplinkMbps != 8) throw new Exception("Incorrect calibration or transfer statistics.");
timer.Advance();
if (transfers.Read() is not { DownloadMbps: null, UploadMbps: null }) throw new Exception("Stale bandwidth.");
Console.WriteLine("PASS checked FP32 median, cached calibration, API RTT, independent upload and download aging.");
internal sealed class Clock : TimeProvider
{
    private DateTimeOffset _time = DateTimeOffset.UtcNow;
    public void Advance() => _time += TimeSpan.FromMinutes(16);
    public override DateTimeOffset GetUtcNow() => _time;
}

internal sealed class Stub : HttpMessageHandler
{
    public int Calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri?.AbsolutePath != "/api/tasks/network-stats" || request.Method != HttpMethod.Head)
            throw new Exception("Unexpected external request.");
        Calls++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
    }
}
