#if WINDOWS
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Desktop.Services.Isolation;

namespace InfiniteGPU.Desktop.Services;

// The desktop and the worker have different package visibility. Advertise only precision
// modes reproducible by the executable, token, process budget and thread count used for work.
internal sealed record NpuWorkerProof(NpuDevice Device, InferenceBudget Budget, int Threads,
    bool Floating, bool Quantized, bool QueryPackages, long Measured)
{
    internal NpuInfosDto? Info => Floating ? Device.Info : Quantized ? Device.Info with { Gflops = null } : null;

    internal bool Current => Stopwatch.GetElapsedTime(Measured) < TimeSpan.FromMinutes(Floating || Quantized ? 15 : 1);

    internal bool AppliesTo(NpuDevice? current, int threads, InferenceBudget budget) =>
        ReferenceEquals(current, Device) && threads == Threads && budget == Budget && Current;

    internal static async Task<NpuWorkerProof> MeasureAsync(NpuDevice device, InferenceBudget budget, int threads,
        bool catalogAvailable, Func<WorkerDevice, bool, CancellationToken, Task<bool>> run, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var target = new WorkerDevice(DeviceKind.Npu, Required: true, Vendor: device.VendorId,
            Hardware: device.DeviceId, Provider: device.Info.Provider, Threads: threads);
        try
        {
            // Prefer a worker with no capabilities. Do not retry with broader visibility
            // if it can already use the selected provider.
            for (int attempt = 0; attempt < (catalogAvailable ? 2 : 1); attempt++)
            {
                bool floating = device.Info.Gflops > 0 && await TestAsync(false).ConfigureAwait(false);
                bool quantized = device.QuantizedVerified && await TestAsync(true).ConfigureAwait(false);
                limit.Token.ThrowIfCancellationRequested();
                if (floating || quantized)
                    return new(device, budget, threads, floating, quantized, target.QueryNpuPackages,
                        Stopwatch.GetTimestamp());
                target = target with { QueryNpuPackages = true };
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested) { }
        ct.ThrowIfCancellationRequested();
        return new(device, budget, threads, false, false, false, Stopwatch.GetTimestamp());

        async Task<bool> TestAsync(bool quantized)
        {
            limit.Token.ThrowIfCancellationRequested();
            try { return await run(target, quantized, limit.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or
                InvalidOperationException or NotSupportedException or UnauthorizedAccessException or
                InsufficientMemoryException or Win32Exception)
            {
                return false;
            }
        }
    }
}

public sealed partial class OnnxRuntimeService
{
    private volatile NpuWorkerProof? _workerProof;

    private NpuWorkerProof? VerifiedNpu => _workerProof is { Current: true, Info: not null } proof &&
        proof.Threads == settings.SharingThreads && proof.Budget.ProcessBytes <= settings.SharingMemoryBytes &&
        ReferenceEquals(proof.Device, _devices.ActiveNpu) ? proof : null;

    // Called with the provider slot held. Active tasks never share the probe's job or its memory.
    internal async Task<NpuInfosDto?> VerifyNpuAsync(NpuInfosDto? measured, long availableRam, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (measured == null || !_initialized || _devices.ActiveNpu is not { } current || current.Info != measured)
        {
            _workerProof = null;
            return null;
        }
        const long graph = 32L << 20;
        InferenceBudget budget;
        try { budget = _sessions.Budget(graph, accelerated: true); }
        catch (InsufficientMemoryException)
        {
            _workerProof = null;
            return null;
        }
        if (budget.ProcessBytes > availableRam || budget.GraphBytes < graph)
        {
            _workerProof = null;
            return null;
        }
        int threads = settings.SharingThreads;
        if (_workerProof is { } cached && cached.AppliesTo(current, threads, budget)) return cached.Info;

        _workerProof = null;
        _sessions.Release();
        var proof = await NpuWorkerProof.MeasureAsync(current, budget, threads,
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100), RunAsync, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(current, _devices.ActiveNpu) || threads != settings.SharingThreads ||
            budget.ProcessBytes > settings.SharingMemoryBytes) return null;
        _workerProof = proof;
        return proof.Info;

        async Task<bool> RunAsync(WorkerDevice target, bool quantized, CancellationToken token)
        {
            var model = NpuCalibration.Model(quantized);
            using var child = new InferenceProcess(target, budget);
            for (int sample = 0; sample < 2; sample++)
            {
                var result = await child.ExecuteAsync(model, [NpuCalibration.Input(quantized, sample)],
                    TimeSpan.FromSeconds(12), token).ConfigureAwait(false);
                if (result.Device != "npu" || result.Outputs is not [var output] ||
                    !NpuCalibration.Correct(output, quantized, sample)) return false;
            }
            return true;
        }
    }
}
#endif
