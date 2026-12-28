using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Runtime;

/// <summary>Local, trusted backend and its current memory budget, including the host's workspace reserve.</summary>
public sealed record RegionHardware(IRegionBackend Backend, long AvailableBytes, long WorkspaceBytes = 0);

public enum ProbeStatus { InsufficientMemory, Unavailable, InvalidResult, Verified, PlacementNotVerified }

/// <summary>Evidence for this synthetic sample only. Run includes all provider transfers and synchronization.</summary>
public sealed record RegionMeasurement(ExecutionTarget Target, OperationKind Operation, ScalarType DataType,
    ScalarType OutputType, long InputBytes, long OutputBytes, long Work, ProbeStatus Status,
    TimeSpan Compilation, TimeSpan FirstRun, TimeSpan Run, TimeSpan HostCopy)
{
    public bool Supported => Status == ProbeStatus.Verified;
}

/// <summary>
/// Bounded, serial discovery for one hardware and consent snapshot. Repeat after driver or resource changes.
/// A successful sample supplies a cost hint. Every selected slice still has to compile on its exact target.
/// </summary>
public sealed partial class RegionCalibration
{
    private readonly ImmutableArray<RegionDevice> _devices;
    public ImmutableArray<RegionMeasurement> Measurements { get; }

    private RegionCalibration(ImmutableArray<RegionDevice> devices, ImmutableArray<RegionMeasurement> measurements)
    {
        _devices = devices;
        Measurements = measurements;
    }

    /// <summary>Limit discovery to operator/type pairs in a program. Probes never use request inputs.
    /// Only known repetitions of that exact program in a cacheable session may share its setup cost.</summary>
    public static RegionCalibration Measure(IEnumerable<RegionHardware> devices, ExecutionPolicy policy,
        CancellationToken cancellation, TensorRegion? workload = null, int scheduledExecutions = 1)
    {
        cancellation.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(scheduledExecutions);
        if (scheduledExecutions > 1) ArgumentNullException.ThrowIfNull(workload);
        RegionHardware[] hardware = [.. devices.Take(17)];
        if (hardware.Length is < 1 or > 16 ||
            hardware.Any(d => d.AvailableBytes < 0 || d.WorkspaceBytes < 0) ||
            hardware.Select(d => d.Backend.Target).Distinct().Count() != hardware.Length)
            throw new ArgumentException("Expected 1 to 16 unique device budgets.", nameof(devices));

        var kinds = workload == null ? ProbeKind.All().ToArray() :
            workload.Steps.Select(step => ProbeKind.Of(workload, step)).Distinct().ToArray();
        var profiles = ImmutableArray.CreateBuilder<RegionDevice>();
        var evidence = ImmutableArray.CreateBuilder<RegionMeasurement>();
        foreach (var device in hardware)
        {
            if (!RegionPlanner.Allowed(device.Backend.Target, policy)) continue;
            var samples = new Dictionary<ProbeKind, Pair>();
            foreach (var kind in kinds)
            {
                // A fixture cannot qualify a different pair of branches or a different
                // loop body on an accelerator. Keep automatic estimates CPU-only.
                if (ControlFlow.Supports(kind.Operation) && device.Backend.Target.Processor != Processor.Cpu)
                    continue;
                var small = Test(device, kind, 8, cancellation);
                var large = Test(device, kind, LargeSide(workload, kind, device), cancellation);
                evidence.Add(small);
                evidence.Add(large);
                if (small.Supported || large.Supported) samples.Add(kind, new(small, large));
            }
            if (samples.Count == 0) continue;
            var costs = samples.ToFrozenDictionary();
            // Keep the measurements independent of the model's lifetime. Split programs and
            // an unrelated request with the same operator names pay their own full setup.
            WeakReference<TensorRegion>? repeat = null;
            if (scheduledExecutions > 1 && device.Backend is IRegionProgramCache cache &&
                cache.CanRetain(workload!, cancellation))
                repeat = new(workload!);
            profiles.Add(new(device.Backend, device.AvailableBytes,
                r => Estimate(r, costs, device.WorkspaceBytes,
                    repeat != null && repeat.TryGetTarget(out var original) && ReferenceEquals(r, original)
                        ? scheduledExecutions : 1)) { Calibrated = true });
        }
        cancellation.ThrowIfCancellationRequested();
        return new(profiles.ToImmutable(), evidence.ToImmutable());
    }

    public RegionPlanner CreatePlanner() => _devices.IsEmpty
        ? throw new NotSupportedException("No permitted device passed calibration.")
        : new(_devices);

    private static int LargeSide(TensorRegion? workload, ProbeKind kind, RegionHardware device)
    {
        if (workload == null || kind.Operation is not (OperationKind.MatMul or OperationKind.Gemm) ||
            kind.Type != ScalarType.Float32) return 128;
        long work = 0;
        for (int i = 0; i < workload.Steps.Length; i++)
            if (ProbeKind.Of(workload, workload.Steps[i]) == kind)
                work = Math.Max(work, RegionWork.EstimateStep(workload, i));
        // Reuse the dashboard matrix size as an upper bound. Never extrapolate a large
        // working set solely from an 8x8 dispatch or grow the probe past its budget.
        int side = Math.Clamp((int)Math.Ceiling(Math.Cbrt(work / 2d)), 128, MatrixCalibration.Dimension);
        long capacity = device.AvailableBytes - device.WorkspaceBytes;
        return (3L * side * side + side) * sizeof(float) <= capacity ? side : 128;
    }

    private static RegionMeasurement Test(RegionHardware device, ProbeKind kind, int side, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var probe = new CalibrationProbe(kind, side);
        // The CTC table contains -Infinity precisely at unreachable states.
        // Compare the entire table bit for bit, including those locations.
        return Test(device, kind, probe.Program, probe.Data, ct,
            exact: kind.Operation == OperationKind.BitCast || kind.Alignment == CtcPort.LogAlpha);
    }

    private static RegionMeasurement Test(RegionHardware device, ProbeKind kind, TensorRegion program,
        Func<int, (byte[][] Inputs, byte[] Expected)> data, CancellationToken ct, bool exact = false,
        bool preserveInputs = false)
    {
        device = device with { Backend = device.Backend.Bind(program) };
        var output = program.Values[^1];
        long work = RegionWork.Estimate(program);
        TimeSpan compilation = default, first = default, run = default, copy = default;
        if (program.HasVariableOutputs && (!device.Backend.SupportsVariableOutputs ||
            output.Bytes == 0 && device.Backend.Target.Processor != Processor.Cpu))
            return Result(ProbeStatus.Unavailable);
        if (device.Backend.RequiredBytes(program) > device.AvailableBytes - device.WorkspaceBytes)
            return Result(ProbeStatus.InsufficientMemory);
        try
        {
            long start = Stopwatch.GetTimestamp();
            using var compiled = device.Backend.Compile(program, ct);
            compilation = Elapsed(start);
            Span<long> runs = stackalloc long[3];
            Span<long> copies = stackalloc long[3];
            var staging = new byte[program.Values.Max(t => t.Bytes)];
            for (int pass = 0; pass <= runs.Length; pass++)
            {
                ct.ThrowIfCancellationRequested();
                var (inputs, expected) = data(pass);
                var originals = exact || preserveInputs ? inputs.Select(input => (byte[])input.Clone()).ToArray() : null;
                // This measures host-side staging only. Provider-specific DMA and waits remain in Run.
                start = Stopwatch.GetTimestamp();
                foreach (byte[] input in inputs) input.CopyTo(staging, 0);
                expected.CopyTo(staging, 0);
                var copied = Elapsed(start);
                start = Stopwatch.GetTimestamp();
                var actual = program.HasVariableOutputs ? program.RunChecked(compiled, inputs, ct, out _) : compiled.Run(inputs, ct);
                var duration = Elapsed(start);
                ct.ThrowIfCancellationRequested();
                if (pass == 0) first = duration;
                else
                {
                    runs[pass - 1] = duration.Ticks;
                    copies[pass - 1] = copied.Ticks;
                }
                if (compiled.ObservedTarget != device.Backend.Target)
                    return Result(ProbeStatus.PlacementNotVerified);
                if (actual.IsDefault || actual.Length != 1 || actual[0] == null ||
                    (exact ? !expected.AsSpan().SequenceEqual(actual[0]) : !Matches(output.Type, expected, actual[0])))
                    return Result(ProbeStatus.InvalidResult);
                if (originals != null)
                    for (int i = 0; i < inputs.Length; i++)
                        if (!originals[i].AsSpan().SequenceEqual(inputs[i])) return Result(ProbeStatus.InvalidResult);
            }
            runs.Sort();
            copies.Sort();
            run = TimeSpan.FromTicks(runs[1]);
            copy = TimeSpan.FromTicks(copies[1]);
            return Result(ProbeStatus.Verified);
        }
        catch (Exception error) when (error is RegionUnavailableException or NotSupportedException or
            DllNotFoundException or EntryPointNotFoundException or InvalidDataException)
        {
            ct.ThrowIfCancellationRequested();
            return Result(error is InvalidDataException ? ProbeStatus.InvalidResult : ProbeStatus.Unavailable);
        }

        RegionMeasurement Result(ProbeStatus status) => new(device.Backend.Target, kind.Operation, kind.Type,
            output.Type, program.Values.Take(program.InputCount).Sum(v => (long)v.Bytes), output.Bytes,
            work, status, compilation, first, run, copy);
    }

    private static TimeSpan Elapsed(long start) => TimeSpan.FromTicks(Math.Max(1, Stopwatch.GetElapsedTime(start).Ticks));

    private static bool Matches(ScalarType type, ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        if (actual.Length != expected.Length) return false;
        if (type != ScalarType.Float32) return actual.SequenceEqual(expected);
        var reference = MemoryMarshal.Cast<byte, float>(expected);
        var observed = MemoryMarshal.Cast<byte, float>(actual);
        for (int i = 0; i < reference.Length; i++)
            if (!float.IsFinite(observed[i]) || !float.IsFinite(reference[i]) ||
                MathF.Abs(observed[i] - reference[i]) > 5e-5f + 1e-4f * MathF.Abs(reference[i])) return false;
        return true;
    }

    private readonly record struct Pair(RegionMeasurement Small, RegionMeasurement Large)
    {
        public RegionMeasurement? Select(TensorRegion region, int step, long work)
        {
            bool accelerator = Small.Target.Processor != Processor.Cpu;
            // If discovery only exercised one size, both arithmetic and transfers have to
            // fit that observation. The planner still checks exact resident and scratch bytes.
            if (accelerator && (!Large.Supported || Large.Work <= Small.Work))
            {
                long inputs = 0;
                foreach (int id in region.Steps[step].Inputs) inputs += region.Values[id].Bytes;
                long outputs = region.Values[region.InputCount + step].Bytes;
                bool Fits(RegionMeasurement measured) => measured.Supported && work <= measured.Work &&
                    inputs <= measured.InputBytes && outputs <= measured.OutputBytes;
                return Fits(Small) ? Small : Fits(Large) ? Large : null;
            }
            if (Large.Status == ProbeStatus.InsufficientMemory) return Small;
            return KernelTiming.PreferSmall(work, Small.Work, Large.Work, false) ? Small : Large;
        }

        // The first measured compilation can also pay for process-wide initialization. That cost
        // has already been paid by discovery, so retain the cheaper verified setup of the two.
        public long Setup => Math.Min(SetupOf(Small), SetupOf(Large));

        private static long SetupOf(RegionMeasurement sample) => sample.Supported
            ? sample.Compilation.Ticks + Math.Max(0, sample.FirstRun.Ticks - sample.Run.Ticks)
            : long.MaxValue;

        // Fit a non-negative fixed dispatch cost to both points when possible.
        public long Dispatch
        {
            get
            {
                if (!Small.Supported || !Large.Supported || Large.Work <= Small.Work) return 0;
                long small = Residual(Small), large = Residual(Large);
                double slope = (double)(large - small) / (Large.Work - Small.Work);
                return (long)Math.Clamp(small - slope * Small.Work, 0, Math.Min(small, large) - 1);
            }
        }
    }

    private static long Residual(RegionMeasurement sample) => Math.Max(1, sample.Run.Ticks - sample.HostCopy.Ticks);

    private static RegionCost? Estimate(TensorRegion region, FrozenDictionary<ProbeKind, Pair> samples, long workspace,
        int scheduledExecutions)
    {
        double compute = 0, ticksPerByte = 0;
        long dispatch = 0, compile = 0;
        for (int i = 0; i < region.Steps.Length; i++)
        {
            if (!samples.TryGetValue(ProbeKind.Of(region, region.Steps[i]), out var pair)) return null;
            long work = RegionWork.EstimateStep(region, i);
            if (pair.Select(region, i, work) is not { Supported: true } sample) return null;
            long fixedCost = pair.Dispatch;
            compute += (double)(Residual(sample) - fixedCost) * work / sample.Work;
            // A compiled slice pays setup, first-use overhead and dispatch once. Count only external ports.
            dispatch = Math.Max(dispatch, fixedCost);
            compile = Math.Max(compile, pair.Setup);
            long transfer = sample.Run.Ticks - Residual(sample);
            ticksPerByte = Math.Max(ticksPerByte, (double)transfer / (sample.InputBytes + sample.OutputBytes));
        }
        if (compile > 0) compile = 1 + (compile - 1) / scheduledExecutions;
        long bytes = 0;
        for (int i = 0; i < region.InputCount; i++) bytes += region.Values[i].Bytes;
        foreach (int id in region.Outputs) bytes += region.Values[id].Bytes;
        double copies = ticksPerByte * bytes;
        // Keep even the longest valid route representable in RegionPlanner's checked tick arithmetic.
        if (compute + copies + dispatch + compile >= long.MaxValue / RegionPlanner.MaxParts) return null;
        return new((long)Math.Ceiling(compute), compile, (long)Math.Ceiling(copies), dispatch, workspace, 0);
    }
}
