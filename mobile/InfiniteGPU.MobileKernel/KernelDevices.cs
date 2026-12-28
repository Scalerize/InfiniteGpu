using System.Runtime.InteropServices;
using InfiniteGPU.Mobile.Bridge;
using InfiniteGPU.Mobile.Diagnostics.Vulkan;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.MobileKernel;

/// <summary>Device permission is process-local. Never take a device handle, plugin path or shader from the client.</summary>
internal sealed class KernelDevices
{
    private readonly HashSet<ExecutionTarget> _verified = [];
    private AndroidExecutionTargets _drivers;
    private string? _renderer;

    internal async Task<double[]> MeasureAsync(KernelEvidence request, CancellationToken ct)
    {
        _verified.Clear();
        _renderer = null;
        _drivers = request.Targets.Any(t => t.Provider == "LiteRT") ? InstalledDrivers() : default;
        var rates = new double[request.Targets.Length];
        bool Allowed() => !ct.IsCancellationRequested;
        if (request.VulkanRenderer != null)
        {
            try
            {
                var test = await VulkanProbe.IdentifyAsync(GpuProbeBudget.AllocationLimit, Allowed).ConfigureAwait(false);
                if (test.Renderer == request.VulkanRenderer && test.Output.AsSpan().SequenceEqual(ConvolutionSample.Expected))
                    _renderer = test.Renderer;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* Optional, including absent device node. */ }
        }
        foreach (var backend in _drivers.Create(Allowed, request.Targets, _renderer))
        {
            ct.ThrowIfCancellationRequested();
            int index = Array.IndexOf(request.Targets, backend.Target);
            if (index < 0 || _verified.Contains(backend.Target)) continue;
            try
            {
                var rate = MatrixCalibration.Measure(backend, Allowed, ct);
                ct.ThrowIfCancellationRequested();
                if (rate is not > 0 || KernelWire.InvalidRate(rate.Value)) continue;
                _verified.Add(backend.Target);
                rates[index] = rate.Value;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* Keep the independently proven targets. */ }
        }
        ct.ThrowIfCancellationRequested();
        return rates;
    }

    internal PhoneAcceleration? Resolve(KernelEvidence facts, CancellationToken ct)
    {
        if (facts.Targets.Length == 0) return null;
        if (facts.Targets.Any(t => !_verified.Contains(t)) ||
            (facts.Targets.Contains(new ExecutionTarget(Processor.Gpu, "Vulkan")) &&
                (_renderer == null || facts.VulkanRenderer != _renderer))) throw new InvalidDataException();
        return new PhoneAcceleration(facts.Targets, (region, allowed) =>
            _drivers.Create(allowed, facts.Targets, _renderer, region),
            () => !ct.IsCancellationRequested);
    }

    private static unsafe AndroidExecutionTargets InstalledDrivers()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64) return default;
        try
        {
            // Bionic Dl_info has four pointer fields. Ask about the entry point of this service
            // only. Never accept a path over IPC or inspect the application's writable storage.
            nint* info = stackalloc nint[4];
            if (Native.dladdr(&KernelService.Create, info) == 0 || info[0] == 0 || info[1] == 0) return default;
            byte* name = (byte*)info[0];
            int length = 0;
            while (length < 4096 && name[length] != 0) length++;
            return length is 0 or 4096 ? default :
                AndroidExecutionTargets.FromKernelImage(Marshal.PtrToStringUTF8(info[0], length));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return default;
        }
    }
}
