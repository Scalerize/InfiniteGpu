using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Services.Inference;

namespace InfiniteGPU.Desktop.Services;

/// <summary>One verified selection per execution settings instance, shared by inventory and inference.</summary>
internal sealed class AcceleratorSelection
{
    private static readonly ConditionalWeakTable<object, AcceleratorSelection> Instances = new();
    private readonly Lazy<Task> _startup;
    private readonly Func<CancellationToken, AdapterSnapshot?> _scanGpu;
    private readonly Func<CancellationToken, Task<NpuDevice?>> _scanNpu;
    private readonly TimeProvider _clock;
    private volatile AdapterSnapshot? _gpu;
    private volatile NpuDevice? _npu;
    private long _measured;
    internal DateTimeOffset CalibratedAt { get; private set; }

    internal static AcceleratorSelection For(object scope, int preference) =>
        Instances.GetValue(scope, _ => new(preference));

    private AcceleratorSelection(int preference) : this(ct => SelectGpu(preference, ct), NpuDevice.FindAsync, TimeProvider.System) { }

    internal AcceleratorSelection(Func<CancellationToken, AdapterSnapshot?> scanGpu,
        Func<CancellationToken, Task<NpuDevice?>> scanNpu, TimeProvider clock)
    {
        _scanGpu = scanGpu;
        _scanNpu = scanNpu;
        _clock = clock;
        _startup = new(() => Task.Run(() => DiscoverAsync(CancellationToken.None)));
    }

    private async Task DiscoverAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        AdapterSnapshot? gpu = null;
        NpuDevice? npu = null;
        try { gpu = _scanGpu(ct); }
        catch (Exception error) when (OptionalFailure(error))
        {
            Debug.WriteLine($"DirectML discovery unavailable ({error.GetType().Name}).");
        }
        ct.ThrowIfCancellationRequested();
        try { npu = await _scanNpu(ct).ConfigureAwait(false); }
        catch (Exception error) when (OptionalFailure(error))
        {
            Debug.WriteLine($"NPU discovery unavailable ({error.GetType().Name}).");
        }
        // A canceled refresh must not publish half an inventory.
        ct.ThrowIfCancellationRequested();
        _gpu = gpu;
        _npu = npu;
        _measured = _clock.GetTimestamp();
        CalibratedAt = _clock.GetUtcNow();
    }

    internal Task InitializeAsync() => _startup.Value;
    internal Task PrepareForDisplayAsync() => WaitForDisplayAsync(InitializeAsync(), TimeSpan.FromSeconds(2));

    // Only the startup screen has a deadline. Neither cancellation of a caller nor
    // that deadline cancels the shared probe. Capability publication waits for it.
    internal static async Task WaitForDisplayAsync(Task discovery, TimeSpan maximumWait)
    {
        try { await discovery.WaitAsync(maximumWait).ConfigureAwait(false); }
        catch (TimeoutException) { /* The same task continues off the UI thread. */ }
    }

    private static bool OptionalFailure(Exception error) =>
        error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    internal int? SelectedGpuIndex => _gpu?.Index;
    internal long? SelectedGpuLuid => _gpu?.Luid;
    internal AdapterSnapshot? ActiveGpu => _gpu is { } gpu && WindowsAdapter.Read(gpu) != null ? gpu : null;
    internal NpuDevice? ActiveNpu => _npu is { } npu && npu.IsPresent() ? npu : null;
    internal bool IsGpuReady => ActiveGpu != null;
    internal bool IsNpuReady => ActiveNpu != null;

    internal static AdapterSnapshot? SelectGpu(int preference, CancellationToken ct = default) =>
        Pick(WindowsAdapter.Enumerate(preference), preference, adapter =>
        {
            ct.ThrowIfCancellationRequested();
            return ComputeCalibration.Measure(adapter.Index, ct, adapter.VendorId);
        });

    // Score the same end-to-end FP32 kernel on each real device. A failed or non-finite
    // measurement cannot win, even with more reported VRAM or a preferred DXGI index.
    internal static AdapterSnapshot? Pick(IEnumerable<AdapterSnapshot> inventory, int preference,
        Func<AdapterSnapshot, double?> measure)
    {
        if (preference is -1 or < -2 or > 63) return null;
        return inventory.Where(a => a.Index is >= 0 and <= 63 && a.Luid != 0 && a.VendorId is not (0 or 0x1414) &&
                    (preference == -2 || preference == a.Index))
            .Select(a => a with { Info = a.Info with { Gflops = measure(a) } })
            .Where(a => a.Info.Gflops is > 0 and < double.PositiveInfinity)
            // A lease needs a positive DXGI budget. An unavailable fast card must
            // not hide a second usable adapter from the scheduler.
            .OrderByDescending(a => a.Info.AvailableGb is > 0)
            .ThenByDescending(a => a.Info.Gflops).ThenByDescending(a => a.Info.AvailableGb)
            .ThenBy(a => a.Index).FirstOrDefault();
    }

    // The provider owns the idle execution slot and the metrics service serializes discovery.
    // Re-enumerate even if the previous scan found no usable accelerator.
    internal Task RefreshIfDueAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_clock.GetElapsedTime(_measured) < TimeSpan.FromMinutes(15) &&
            (_gpu == null || IsGpuReady) && (_npu == null || IsNpuReady)) return Task.CompletedTask;
        return DiscoverAsync(ct);
    }

    internal GpuInfosDto GpuMetrics() => _gpu is { } gpu && WindowsAdapter.Read(gpu) is { } current
        ? current with { Gflops = gpu.Info.Gflops } : new();

    internal NpuInfosDto? NpuMetrics() => _npu is { } npu && npu.IsPresent() ? npu.Info : null;

    internal InferenceSession CreateGpu(byte[] model, bool strict)
    {
        if (_gpu is not { } gpu || WindowsAdapter.Read(gpu) == null)
            throw new NotSupportedException("The selected DirectML device is unavailable.");
        return InferenceDevices.CreateGpu(model, gpu.Index, strict);
    }

    internal InferenceSession CreateNpu(byte[] model, bool strict) =>
        _npu?.CreateSession(model, strict) ?? throw new NotSupportedException("The selected NPU is unavailable.");

    internal bool VerifyGpu(InferenceSession session) => _gpu is { } gpu && WindowsAdapter.Read(gpu) != null &&
        InferenceDevices.HasGpuPlacement(session, gpu.VendorId);

    internal bool VerifyNpu(InferenceSession session) => _npu?.HasPlacement(session) == true;
}
