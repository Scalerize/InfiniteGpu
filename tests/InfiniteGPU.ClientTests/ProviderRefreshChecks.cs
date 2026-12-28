using InfiniteGPU.ClientBridge;
using InfiniteGPU.Desktop.Services;

internal static class ProviderRefreshChecks
{
    internal static async Task RunAsync()
    {
        await CheckExclusionAsync();
        await CheckRediscoveryAsync();
        await CheckHardwareAsync();
    }

    private static async Task CheckExclusionAsync()
    {
        var slot = new ProviderSlot();
        using (await slot.EnterAsync(default))
        {
            Require(slot.TryEnter() == null);
            using var cancel = new CancellationTokenSource();
            var waiting = slot.EnterAsync(cancel.Token);
            Require(!waiting.IsCompleted);
            await cancel.CancelAsync();
            try { using var leaked = await waiting; throw new InvalidOperationException("The canceled job acquired the slot."); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
        var update = slot.TryEnter() ?? throw new InvalidOperationException("Hardware slot remained busy.");
        var execution = slot.EnterAsync(default);
        Require(!execution.IsCompleted);
        update.Dispose();
        update.Dispose();
        using (await execution) Require(slot.TryEnter() == null);
        Console.WriteLine("PASS desktop lease and recalibration are mutually exclusive, canceled waiters acquire no slot.");
    }

    private static async Task CheckRediscoveryAsync()
    {
        var clock = new ProbeClock();
        int gpuScans = 0, npuScans = 0;
        using var revoked = new CancellationTokenSource();
        var devices = new AcceleratorSelection(_ => (++gpuScans) switch
        {
            1 => null,
            2 => Gpu(77),
            3 => Gpu(81),
            4 => throw new InvalidOperationException("Driver withdrawn."),
            _ => Gpu(83)
        }, _ =>
        {
            npuScans++;
            if (npuScans == 2) throw new NotSupportedException("No NPU driver.");
            if (npuScans == 3) revoked.Cancel();
            return Task.FromResult<NpuDevice?>(null);
        }, clock);
        await devices.InitializeAsync();
        await devices.RefreshIfDueAsync(default);
        Require(devices.SelectedGpuLuid == null && gpuScans == 1 && npuScans == 1);
        clock.Advance();
        await devices.RefreshIfDueAsync(default);
        Require(devices.SelectedGpuLuid == 77 && gpuScans == 2 && npuScans == 2);
        var before = devices.CalibratedAt;

        clock.Advance();
        try { await devices.RefreshIfDueAsync(revoked.Token); throw new InvalidOperationException("Revoked scan was published."); }
        catch (OperationCanceledException) when (revoked.IsCancellationRequested) { }
        Require(devices.SelectedGpuLuid == 77 && devices.CalibratedAt == before);
        await devices.RefreshIfDueAsync(default);
        Require(devices.SelectedGpuLuid == null && gpuScans == 4 && npuScans == 4 && devices.CalibratedAt > before);
        clock.Advance();
        await devices.RefreshIfDueAsync(default);
        Require(devices.SelectedGpuLuid == 83 && gpuScans == 5 && npuScans == 5);
        Console.WriteLine("PASS absent, added, canceled replacement, failed and recovered adapters with independent NPU scan.");

        static AdapterSnapshot Gpu(long id) => new(0, id, 0x8086, new("GPU", "Intel", 1, 1, 200, 0, id));
    }

    private static async Task CheckHardwareAsync()
    {
        using var http = new HttpClient(new Stub()) { BaseAddress = new Uri("https://loopback.invalid") };
        var settings = ExecutionSettings.Load();
        var devices = AcceleratorSelection.For(settings, settings.DirectMlAdapterIndex);
        var hardware = new HardwareMetricsService(http, settings, new TransferMetrics(new ProbeClock()));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var denied = await hardware.CollectOfferAsync(false, deadline.Token);
        Require(denied.Gpu == new GpuInfosDto() && denied.Npu == null && devices.SelectedGpuLuid == null);
        var sample = await hardware.CollectOfferAsync(true, deadline.Token);
        if (sample.Gpu.AdapterLuid.HasValue)
            Require(sample.Gpu.AdapterLuid == devices.SelectedGpuLuid && sample.Gpu.Gflops > 0 && devices.IsGpuReady);
        if (sample.Npu != null) Require(devices.IsNpuReady);
        var after = await hardware.CollectOfferAsync(false, deadline.Token);
        Require(after.Gpu == new GpuInfosDto() && after.Npu == null && after.Cpu.Gflops > 0);
        Console.WriteLine($"PASS Windows offer veto before and after local discovery, GPU={sample.Gpu.AdapterLuid.HasValue}, NPU={sample.Npu != null}.");
    }

    private sealed class ProbeClock : TimeProvider
    {
        private long _time;
        public override long GetTimestamp() => _time;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_time);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance() => _time += TimeSpan.FromMinutes(15).Ticks;
    }

    private static void Require(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Incorrect provider device selection.");
    }
}
