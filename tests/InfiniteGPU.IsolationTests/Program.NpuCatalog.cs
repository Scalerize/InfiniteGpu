using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Isolation;

namespace InfiniteGPU.IsolationTests;

internal static partial class Program
{
    private static async Task VerifyNpuCatalog()
    {
        const string provider = "OpenVINOExecutionProvider";
        var device = new NpuDevice(new("test", provider, "Intel", 1.25), 0x8086, 0x13)
            { QuantizedVerified = true };
        using var pool = new InferenceWorkerPool(Settings());
        var budget = pool.Budget(32L << 20, accelerated: true);
        var calls = new List<(bool Catalog, bool Quantized)>();
        Task<NpuWorkerProof> Probe(Func<bool, bool, bool> result, bool windows = true,
            CancellationToken ct = default) =>
            NpuWorkerProof.MeasureAsync(device, budget, 2, windows, (target, quantized, token) =>
            {
                token.ThrowIfCancellationRequested();
                Check(target.Kind == DeviceKind.Npu && target.Required && target.Provider == provider &&
                    target.Hardware == device.DeviceId && target.Vendor == device.VendorId && target.Threads == 2,
                    "Unbound NPU verification.");
                calls.Add((target.QueryNpuPackages, quantized));
                return Task.FromResult(result(target.QueryNpuPackages, quantized));
            }, ct);

        var both = await Probe((_, _) => true);
        Check(both.Info == device.Info && both.Quantized && !both.QueryPackages &&
            calls.SequenceEqual([(false, false), (false, true)]), "Unexpected permission after a successful probe.");
        Check(both.AppliesTo(device, 2, budget) && !both.AppliesTo(device with { }, 2, budget) &&
            !both.AppliesTo(device, 1, budget) && !both.AppliesTo(device, 2, budget with { TensorBytes = 1 }),
            "The proof survived a device or budget change.");
        var expired = both with
        {
            Measured = both.Measured - 16 * 60 * System.Diagnostics.Stopwatch.Frequency
        };
        Check(!expired.Current && !expired.AppliesTo(device, 2, budget), "Expired evidence was reused.");
        calls.Clear();
        var integer = await Probe((_, quantized) => quantized);
        Check(integer.Info is { Gflops: null } && integer.Quantized && !integer.QueryPackages && calls.Count == 2,
            "An INT8-only worker advertised FP32 throughput or unnecessarily queried packages.");
        calls.Clear();
        var catalog = await Probe((query, quantized) => !query
            ? throw new NotSupportedException() : !quantized);
        Check(catalog.QueryPackages && !catalog.Quantized && catalog.Info == device.Info &&
            calls.SequenceEqual([(false, false), (false, true), (true, false), (true, true)]),
            "Catalog retry did not retain only the verified precision.");
        calls.Clear();
        var unavailable = await Probe((_, _) => throw new TimeoutException(), windows: false);
        Check(!unavailable.QueryPackages && unavailable.Info == null && calls.Count == 2,
            "An unavailable NPU or unsupported OS advertised capabilities.");
        using var source = new CancellationTokenSource();
        await Reject<OperationCanceledException>(() => Probe((_, _) => { source.Cancel(); return true; }, ct: source.Token));
        await Reject<InvalidOperationException>(() =>
        {
            using var invalid = new InferenceProcess(WorkerDevice.Cpu with { QueryNpuPackages = true }, budget);
            return Task.CompletedTask;
        });
        Console.WriteLine("PASS NPU precision, minimal capability, identity, budget, failure and cancellation.");
        // These are the exact bytes used for physical NPU verification. Unsupported
        // admission, serialization or quantization must be visible even on CPU-only CI.
        foreach (bool quantized in new[] { false, true })
        {
            var graph = NpuCalibration.Model(quantized);
            using var child = new InferenceProcess(WorkerDevice.Cpu, pool.Budget(32L << 20, accelerated: false));
            for (int sample = 0; sample < 2; sample++)
            {
                var response = await child.ExecuteAsync(graph, [NpuCalibration.Input(quantized, sample)],
                    TimeSpan.FromSeconds(15), default);
                Check(response.Device == "cpu" && response.Outputs is [var y] &&
                    NpuCalibration.Correct(y, quantized, sample) && !NpuCalibration.Correct(y, quantized, 1 - sample),
                    "Isolated worker could not reproduce a calibration graph or replayed a prior result.");
            }
        }
        Console.WriteLine("PASS isolated FP32 and QDQ calibration on CPU, four outputs of 147456 elements.");
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100)) return;

        var absent = new WorkerDevice(DeviceKind.Npu, Vendor: 0x8086, Hardware: uint.MaxValue,
            Provider: provider) { QueryNpuPackages = true };
        var task = Guid.NewGuid();
        var model = InferenceDevices.ProbeModel();
        Task<OnnxInferenceResult> Run(WorkerDevice target) =>
            pool.ExecuteAsync(model, [Feed("x", new float[] { 1, 2, 3, 4 }, 2, 2)], task, null, target, 65536, default);
        var result = await Run(absent);
        Check(result.Device == "cpu" && ((float[])result.Outputs.Single().Data!).SequenceEqual([7f, 10, 15, 22]),
            "Catalog-enabled AppContainer failed an optional provider fallback.");
        Check((await Run(absent with { QueryNpuPackages = false })).Device == "cpu" && pool.Starts == 2,
            "A worker with packageQuery was reused for a minimal token.");
        await Reject<NotSupportedException>(() => Run(absent with { Required = true }));
        Check(pool.ActiveId == null, "A failed provider remained active.");
        Console.WriteLine("PASS both AppContainer tokens, catalog permission removal and strict missing NPU.");
    }
}
