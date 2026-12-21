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
    private static readonly ConditionalWeakTable<ExecutionSettings, AcceleratorSelection> Instances = new();
    private readonly Lazy<Task> _startup;
    private volatile AdapterSnapshot? _gpu;
    private volatile NpuDevice? _npu;
    private DateTimeOffset _measured;

    internal static AcceleratorSelection For(ExecutionSettings settings) =>
        Instances.GetValue(settings, static config => new(config.DirectMlAdapterIndex));

    private AcceleratorSelection(int preference)
    {
        _startup = new(() => Task.Run(async () =>
        {
            try { _gpu = SelectGpu(preference); }
            catch (Exception error) when (OptionalFailure(error))
            {
                Debug.WriteLine($"DirectML discovery unavailable ({error.GetType().Name}).");
            }
            try { _npu = await NpuDevice.FindAsync().ConfigureAwait(false); }
            catch (Exception error) when (OptionalFailure(error))
            {
                // Driver and WinRT activation errors can arrive as unprojected HRESULTs.
                // A failed optional provider must not prevent local CPU execution.
                Debug.WriteLine($"NPU discovery unavailable ({error.GetType().Name}).");
            }
            _measured = DateTimeOffset.UtcNow;
        }));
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

    private static double? Probe(AdapterSnapshot adapter) =>
        ComputeCalibration.Measure(adapter.Index, CancellationToken.None, adapter.VendorId);

    internal static AdapterSnapshot? SelectGpu(int preference) =>
        Pick(WindowsAdapter.Enumerate(preference), preference, Probe);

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

    // Do not switch LUIDs while a worker has active reservations or cached sessions.
    // A disconnected or failing adapter is unavailable until the next process start.
    internal void RefreshIfDue(CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow - _measured < TimeSpan.FromMinutes(15)) return;
        if (_gpu is { } gpu)
        {
            var speed = WindowsAdapter.Read(gpu) == null
                ? null : ComputeCalibration.Measure(gpu.Index, ct, gpu.VendorId);
            _gpu = speed is > 0 and < double.PositiveInfinity ? gpu with { Info = gpu.Info with { Gflops = speed } } : null;
        }
        ct.ThrowIfCancellationRequested();
        if (_npu is { } npu) _npu = npu.Recheck(ct);
        _measured = DateTimeOffset.UtcNow;
    }

    internal GpuInfosDto GpuMetrics() => _gpu is { } gpu && WindowsAdapter.Read(gpu) is { } current
        ? current with { Gflops = gpu.Info.Gflops } : new();

    internal NpuInfosDto? NpuMetrics() => _npu is { } npu && npu.IsPresent() ? npu.Info : null;

    internal InferenceSession CreateGpu(byte[] model)
    {
        if (_gpu is not { } gpu || WindowsAdapter.Read(gpu) == null)
            throw new NotSupportedException("The selected DirectML device is unavailable.");
        return InferenceDevices.CreateGpu(model, gpu.Index);
    }

    internal InferenceSession CreateNpu(byte[] model) =>
        _npu?.CreateSession(model) ?? throw new NotSupportedException("The selected NPU is unavailable.");

    internal bool VerifyGpu(InferenceSession session) => _gpu is { } gpu && WindowsAdapter.Read(gpu) != null &&
        InferenceDevices.HasGpuPlacement(session, gpu.VendorId);

    internal bool VerifyNpu(InferenceSession session) => _npu?.HasPlacement(session) == true;
}
