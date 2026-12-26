#if ISOLATE_ONNX
// The Windows build uses SQL LocalDB and the actual Windows AppContainer launcher.
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif

namespace InfiniteGPU.Desktop.Constants
{
    // The production address file is deliberately absent from the headless build.
    public static class Constants
    {
        private static Uri? _host;
        public static Uri BackendBaseUri
        {
            get => _host ?? throw new InvalidOperationException("The loopback host has not started.");
            internal set => _host = value is { Scheme: "http", Host: "127.0.0.1", IsLoopback: true }
                ? value : throw new InvalidOperationException("This test only accepts a loopback host.");
        }
    }
}

namespace InfiniteGPU.Desktop.Services
{
    using InfiniteGPU.Contracts.Models;

    // Only Windows inventory and the UI lifetime are simulated. The actual desktop handles every
    // lease, authenticated transfer, cache, compilation, tensor, inference, heartbeat and receipt.
    public sealed class DeviceIdentifierService(string name)
    {
        public Task<string> GetOrCreateIdentifierAsync(CancellationToken ct) => Task.FromResult(name);
    }

    public sealed class HardwareMetricsService(bool constrained)
    {
        public sealed record Cpu(int Cores, double? Gflops);
        public sealed record Gpu(string? Name = null, string? Vendor = null, double? Gflops = null,
            double? BudgetGb = null, double? AvailableGb = null, int? AdapterIndex = null, long? AdapterLuid = null);
        public sealed record Npu(string Name, string Provider, string Vendor, double? Gflops);
        public sealed record Memory(double? TotalGb, double? AvailableGb);
        public sealed record Disk(double? TotalGb, double? FreeGb);
        public sealed record Network(double? DownlinkMbps, double? UplinkMbps, double? LatencyMs);
        public sealed record Snapshot(Cpu Cpu, Gpu Gpu, Npu? Npu, Memory Memory, Disk Storage, Network Network)
        {
            public DeviceMeasurementsDto Measurements(bool accelerators) => new()
            {
                MetricsVersion = 2, Timestamp = DateTimeOffset.UtcNow,
                CpuCores = Cpu.Cores, CpuGflops = Cpu.Gflops,
                GpuName = accelerators ? Gpu.Name : null, NpuName = accelerators ? Npu?.Name : null,
                MemoryTotalGb = Memory.TotalGb, MemoryAvailableGb = Memory.AvailableGb,
                NetworkDownlinkMbps = Network.DownlinkMbps, NetworkUplinkMbps = Network.UplinkMbps,
                NetworkLatencyMs = Network.LatencyMs, StorageFreeGb = Storage.FreeGb, StorageTotalGb = Storage.TotalGb
            };
        }

        public Memory GetMemoryInfo() => new(16, 12);
        internal static Disk GetStorageInfo() => new(64, 32);
        public Task<Snapshot> CollectAsync(CancellationToken ct) =>
            // After sharing and safety margins each constrained offer admits a 42.7 MiB graph,
            // just under the 48 MiB needed for a complete 24 MiB projection and its runtime copy.
            Task.FromResult(new Snapshot(new(4, 200), new(), null, constrained ? new(16, .8) : GetMemoryInfo(),
                new(64, 32), new(100, 50, 5)));
    }

    public sealed class TelemetryService
    {
        public void TrackException(Exception ex, Dictionary<string, string> properties)
        {
            string kind = ex is InvalidOperationException && ex.Message.All(char.IsLetter)
                ? ex.Message : ex.GetType().Name;
            var frame = new System.Diagnostics.StackTrace(ex, true).GetFrame(0);
            Console.Error.WriteLine($"Worker failure in {properties.GetValueOrDefault("context")} ({kind}) " +
                $"at {frame?.GetMethod()?.Name}, source line {frame?.GetFileLineNumber()}.");
        }
    }
}
