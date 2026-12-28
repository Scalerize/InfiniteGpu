using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Mobile.Diagnostics.Vulkan;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>Dashboard throughput comes only from the same matrix calibration as desktop.
/// The separate convolution records are retained locally and never sent to the server.</summary>
internal sealed record PhoneCalibration(DeviceMeasurementsDto Summary, PhoneMeasurement[] Calibration)
{
    internal static readonly PhoneCalibration Empty = new(new DeviceMeasurementsDto { MetricsVersion = 2 }, []);
    internal string? GpuName => Summary.GpuName;
    internal ExecutionTarget[] Proven { get; init; } = [];
    internal RegionMeasurement[] MatrixChains { get; init; } = [];
    internal string? VulkanRenderer { get; init; }

    internal static PhoneCalibration Measure(string? renderer, IEnumerable<IRegionBackend> targets, Func<bool> allowed,
        CancellationToken ct, Action<PhoneCalibration>? progress = null, bool includeMatrixChain = false)
    {
        var proven = new List<ExecutionTarget>();
        var chains = new List<RegionMeasurement>();
        ct.ThrowIfCancellationRequested();
        if (!allowed()) return Empty;
        double? cpu = MatrixCalibration.Measure(OrtRegionBackend.Cpu(1), allowed, ct);
        var timestamp = DateTimeOffset.UtcNow;
        var summary = new DeviceMeasurementsDto
        {
            MetricsVersion = 2, Timestamp = timestamp, CalibratedAt = cpu.HasValue ? timestamp : null,
            CpuGflops = cpu, GpuName = renderer, NpuVerified = false
        };
        // Even enumeration may enter a vendor driver. Preserve completed observations first.
        Publish([]);
        if (renderer != null) targets = targets.Prepend(new VulkanMatrixBackend(renderer, allowed));
        var candidates = new List<IRegionBackend>();
        foreach (var backend in targets.Where(t => t.Target.Index >= 0 && t.Target.Processor is Processor.Gpu or Processor.Npu)
                     .DistinctBy(t => t.Target).Take(8))
        {
            ct.ThrowIfCancellationRequested();
            if (!allowed()) break;
            candidates.Add(backend);
            double? rate;
            try
            {
                rate = MatrixCalibration.Measure(backend, allowed, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A failed device cannot prevent independent targets from reporting their own verified results.
                continue;
            }
            if (rate is not > 0 || !double.IsFinite(rate.Value)) continue;
            ct.ThrowIfCancellationRequested();
            if (!allowed()) break;
            proven.Add(backend.Target);
            timestamp = DateTimeOffset.UtcNow;
            summary = summary with { Timestamp = timestamp, CalibratedAt = timestamp };
            if (backend.Target.Processor == Processor.Gpu && rate > (summary.GpuGflops ?? 0))
                summary = summary with { GpuGflops = rate, GpuName = renderer ?? backend.Target.Provider };
            if (backend.Target.Processor == Processor.Npu && rate > (summary.NpuGflops ?? 0))
                summary = summary with { NpuGflops = rate, NpuVerified = true, NpuName = "Android NPU",
                    NpuProvider = backend.Target.Provider };
            Publish([]);
        }
        var measured = new PhoneAccelerators(allowed).Discover(renderer, ct, candidates, Publish);
        // Diagnostic only. Do not treat successful matrix throughput, convolution or a chain as
        // proof of any other graph. The provider rechecks the exact workload and current grant.
        if (includeMatrixChain)
        {
            foreach (var backend in candidates.Prepend(OrtRegionBackend.Cpu(1)))
            {
                ct.ThrowIfCancellationRequested();
                if (!allowed()) break;
                try
                {
                    var target = backend.Target;
                    var result = RegionCalibration.MeasureMatrixChain(
                        new(backend, GpuProbeBudget.AllocationLimit),
                        new(target.Processor, true), ct);
                    ct.ThrowIfCancellationRequested();
                    if (!allowed()) break;
                    chains.Add(result);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    ex is not (OutOfMemoryException or AccessViolationException))
                {
                    // A driver-specific failure leaves the other independent probes available.
                    continue;
                }
                Publish(measured);
            }
        }
        ct.ThrowIfCancellationRequested();
        return Snapshot(measured);

        void Publish(PhoneMeasurement[] rows)
        {
            ct.ThrowIfCancellationRequested();
            if (allowed()) progress?.Invoke(Snapshot(rows));
        }

        PhoneCalibration Snapshot(PhoneMeasurement[] rows)
        {
            var dedicated = rows.FirstOrDefault(m => m.Kind == "NPU" && m.Verified);
            return new(summary with
            {
                GpuName = summary.GpuName ?? rows.FirstOrDefault(m => m.Kind == "GPU" && m.Verified)?.Device,
                NpuName = summary.NpuName ?? dedicated?.Device, NpuProvider = summary.NpuProvider ?? dedicated?.Provider,
                NpuVerified = summary.NpuVerified == true || dedicated != null
            }, rows) { Proven = [.. proven], MatrixChains = [.. chains], VulkanRenderer = renderer };
        }
    }
}
