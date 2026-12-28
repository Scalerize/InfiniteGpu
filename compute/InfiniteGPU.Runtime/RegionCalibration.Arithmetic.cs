using System.Diagnostics;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Runtime;

public sealed partial class RegionCalibration
{
    // Serial discovery in the resource owner's process, limited to public, synthetic graphs.
    // The full model must still compile with strict device placement inside the worker.
    private static readonly OperationKind[] MeasuredFamilies =
    [
        OperationKind.MatMul, OperationKind.Conv, OperationKind.Gemm, OperationKind.ConvTranspose, OperationKind.Attention
    ];

    public static OnnxTimingsDto? MeasureArithmetic(IEnumerable<RegionHardware> devices, ExecutionPolicy policy,
        TimeSpan budget, CancellationToken cancellation)
    {
        if (budget <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(budget));
        cancellation.ThrowIfCancellationRequested();
        var hardware = DevicesForCalibration(devices, policy);
        return new FamilyPass(hardware, RegionPhase.Inference).Advance(budget, cancellation);
    }

    private static RegionHardware[] DevicesForCalibration(IEnumerable<RegionHardware> devices, ExecutionPolicy policy)
    {
        RegionHardware[] enabled = [.. devices.Where(d => RegionPlanner.Allowed(d.Backend.Target, policy)).Take(4)];
        if (enabled.Length > 3 || enabled.Any(d => d.AvailableBytes < 0 || d.WorkspaceBytes < 0 ||
            d.Backend.Target.Processor is not (Processor.Cpu or Processor.Gpu or Processor.Npu)) ||
            enabled.DistinctBy(d => d.Backend.Target.Processor).Count() != enabled.Length)
            throw new ArgumentException("Expected up to one budget per processor.", nameof(devices));
        return enabled;
    }

    // Each pass belongs to a single hardware snapshot. A partial pair is local to this
    // object and cannot be advertised until the larger graph has also been executed.
    private sealed class FamilyPass(RegionHardware[] devices, RegionPhase phase)
    {
        private readonly Dictionary<Processor, List<KernelTiming>> _samples =
            devices.ToDictionary(d => d.Backend.Target.Processor, _ => new List<KernelTiming>());
        private readonly OperationKind[] _families = phase == RegionPhase.Backward
            // The adjoint of attention is a composition of products and reductions.
            ? [.. MeasuredFamilies.Where(f => f != OperationKind.Attention)] : MeasuredFamilies;
        private RegionMeasurement? _first;
        private int _next;

        internal bool Pending => _samples.ContainsKey(Processor.Cpu) && _next < _families.Length * devices.Length;

        internal OnnxTimingsDto? Advance(TimeSpan budget, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            long started = Stopwatch.GetTimestamp();
            bool progressed = false;
            while (Pending && budget > TimeSpan.Zero && (!progressed || Stopwatch.GetElapsedTime(started) < budget))
            {
                cancellation.ThrowIfCancellationRequested();
                var family = _families[_next / devices.Length];
                var device = devices[_next % devices.Length];
                var kind = new ProbeKind(family, ScalarType.Float32);
                progressed = true;
                if (_first == null)
                {
                    _first = MeasurePoint(device, kind, 8, phase, cancellation);
                    continue;
                }

                int side = family is OperationKind.MatMul or OperationKind.Gemm ? MatrixCalibration.Dimension : 128;
                var first = _first;
                var last = MeasurePoint(device, kind, side, phase, cancellation);
                var pair = new Pair(first, last);
                var sample = new KernelTiming(family.ToString(), first.Work, last.Work, Run(first), Run(last),
                    pair.Setup == long.MaxValue ? 0 : pair.Setup, pair.Dispatch, Math.Max(Copy(first), Copy(last)));
                if (sample.Valid && (phase == RegionPhase.Inference || first.Supported && last.Supported))
                    _samples[device.Backend.Target.Processor].Add(sample);
                _next++;
                _first = null;
            }
            cancellation.ThrowIfCancellationRequested();
            if (!_samples.TryGetValue(Processor.Cpu, out var cpu) || cpu.Count == 0) return null;
            return new([.. cpu], Results(Processor.Gpu), Results(Processor.Npu));

            KernelTiming[] Results(Processor device) => _samples.TryGetValue(device, out var results)
                ? [.. results.Where(point => phase == RegionPhase.Inference ||
                    cpu.Any(host => host.Operation == point.Operation))]
                : [];
        }

        private static long Run(RegionMeasurement point) => point.Supported ? Residual(point) : 0;
        private static double Copy(RegionMeasurement point) => point.Supported
            ? (double)(point.Run.Ticks - Residual(point)) / (point.InputBytes + point.OutputBytes) : 0;
    }

    /// <summary>
    /// Rank a graph using the verified rate of each measured family. Account once for
    /// setup, dispatch and boundary copies. Other work retains its measured matrix prior.
    /// </summary>
    public static double EstimateSeconds(Fp32Workload workload, ReadOnlySpan<KernelTiming> timings,
        double operations, double bytes, double operationsPerSecond, double fallbackSetup, double fallbackCopy,
        bool accelerator, double memorySeconds = 0, bool compiled = false)
    {
        if (!(operationsPerSecond > 0) || operations < 0 || bytes < 0 ||
            !double.IsFinite(memorySeconds) || memorySeconds < 0 || !double.IsFinite(operations) || !double.IsFinite(bytes) || !double.IsFinite(operationsPerSecond))
            return double.PositiveInfinity;
        double prior = Math.Max(operations / operationsPerSecond, memorySeconds) + (compiled ? 0 : fallbackSetup) + fallbackCopy;
        if (workload == default || timings.IsEmpty || !workload.Fits(operations >= long.MaxValue ? long.MaxValue : (long)operations))
            return prior;

        double compute = 0, setup = 0, transfer = 0, measured = 0;
        foreach (var timing in timings)
        {
            long work = workload[timing.Operation];
            if (work <= 0) continue;
            var (sampleWork, run) = timing.Sample(work, accelerator);
            if (run == 0)
            {
                // A failed probe cannot authorize acceleration. The CPU remains the baseline.
                if (accelerator) return double.PositiveInfinity;
                continue;
            }
            compute += (double)(run - timing.Dispatch) * work / sampleWork;
            measured += work;
            setup = Math.Max(setup, (compiled ? 0 : timing.Setup) + timing.Dispatch);
            transfer = Math.Max(transfer, timing.CopyPerByte);
        }
        if (measured <= 0 || measured > operations) return prior;
        double seconds = compute / TimeSpan.TicksPerSecond + (operations - measured) / operationsPerSecond;
        return Math.Max(seconds, memorySeconds) + (setup + bytes * transfer) / TimeSpan.TicksPerSecond;
    }
}
