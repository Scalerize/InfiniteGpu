using System.Collections.Immutable;
using System.Diagnostics;

namespace InfiniteGPU.Runtime;

/// <summary>Estimates for a complete slice, including all host input and output copies.</summary>
public readonly record struct RegionCost(long ComputeTicks, long CompilationTicks, long TransferTicks,
    long SynchronizationTicks, long WorkspaceBytes, long EnergyMicrojoules)
{
    internal long Score(long energyWeight)
    {
        if (ComputeTicks < 0 || CompilationTicks < 0 || TransferTicks < 0 || SynchronizationTicks < 0 ||
            WorkspaceBytes < 0 || EnergyMicrojoules < 0)
            throw new InvalidDataException("Negative placement estimate.");
        return checked(ComputeTicks + CompilationTicks + TransferTicks + SynchronizationTicks +
            energyWeight * EnergyMicrojoules);
    }
}

/// <summary>Only the host supplies calibrated costs and memory ceilings. Null excludes an unsupported region.</summary>
public sealed record RegionDevice(IRegionBackend Backend, long AvailableBytes, Func<TensorRegion, RegionCost?> Estimate)
{
    internal bool Calibrated { get; init; }
}
public sealed record RegionPlacement(int FirstStep, int StepCount, ExecutionTarget Target,
    long InputBytes, long OutputBytes, RegionCost Cost, TimeSpan Elapsed);

/// <summary>One measured implementation, including resident storage and temporary workspace.</summary>
public readonly record struct RegionCandidate(ExecutionTarget Target, RegionCost Cost, long TensorBytes, long AvailableBytes)
{
    internal long? Score(long energyWeight)
    {
        if (TensorBytes < 0 || AvailableBytes < TensorBytes ||
            Cost.WorkspaceBytes > AvailableBytes - TensorBytes) return null;
        return Cost.Score(energyWeight);
    }
}

/// <summary>Plan adjacent slices in SSA order. Compile every slice before executing any of them.</summary>
public sealed partial class RegionPlanner : IRegionExecutor
{
    private readonly ImmutableArray<RegionDevice> _devices;
    private readonly long _energyWeight;
    internal const int MaxParts = 64;
    private const int MaxSpan = 16;

    public RegionPlanner(IEnumerable<RegionDevice> devices, long ticksPerMicrojoule = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ticksPerMicrojoule);
        _energyWeight = ticksPerMicrojoule;
        _devices = [.. devices];
        if (_devices.Length is < 1 or > 16 || _devices.Any(d => d.AvailableBytes < 1 ||
            d.Backend.Target.Processor == Processor.Unverified) ||
            _devices.Select(d => d.Backend.Target).Distinct().Count() != _devices.Length)
            throw new ArgumentException("Expected 1 to 16 unique device profiles.", nameof(devices));
    }

    internal sealed record Slice(TensorRegion Program, ImmutableArray<int> Inputs, ImmutableArray<int> Outputs, int First);
    private sealed record Route(Route? Previous, Slice Slice, RegionDevice Device, RegionCost Cost, long Total, int Count);
    private readonly record struct Rejection(ExecutionTarget Target, int First, int Count);

    internal static bool Allowed(ExecutionTarget target, ExecutionPolicy policy) =>
        target.Processor is Processor.Cpu or Processor.Gpu or Processor.Npu &&
        (policy.Required == null || target.Processor == policy.Required) &&
        (policy.AcceleratorsAllowed || target.Processor == Processor.Cpu);

    /// <summary>Use the same ranking for kernels with native tensor handles, without converting them to byte arrays.</summary>
    public static RegionCandidate? Select(ReadOnlySpan<RegionCandidate> candidates, ExecutionPolicy policy,
        long ticksPerMicrojoule = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ticksPerMicrojoule);
        RegionCandidate? selected = null;
        long best = long.MaxValue;
        foreach (ref readonly var candidate in candidates)
        {
            if (!Allowed(candidate.Target, policy) || candidate.Score(ticksPerMicrojoule) is not { } cost ||
                selected.HasValue && cost >= best) continue;
            best = cost;
            selected = candidate;
        }
        return selected;
    }

    public RegionResult Execute(TensorRegion region, IReadOnlyList<byte[]> inputs, ExecutionPolicy policy,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        long started = Stopwatch.GetTimestamp();
        if (inputs.Count != region.InputCount) throw new InvalidDataException("Input count mismatch.");
        for (int i = 0; i < inputs.Count; i++)
            if (inputs[i].Length != region.Values[i].Bytes) throw new InvalidDataException("Input extent mismatch.");
        var candidates = _devices.Where(d => Allowed(d.Backend.Target, policy) &&
            TrainingPhasePolicy.AllowsRegion(d.Backend, region.Phase)).ToList();
        var failed = ImmutableArray.CreateBuilder<ExecutionTarget>();
        var attempts = ImmutableArray.CreateBuilder<RegionAttempt>();
        var rejected = new HashSet<Rejection>();
        int[] last = LastUses(region);
        while (candidates.Count > 0)
        {
            var route = Choose(region, candidates, last, rejected, cancellation);
            var compiled = new List<ICompiledRegion>(route.Length);
            var compilation = new TimeSpan[route.Length];
            try
            {
                foreach (var part in route)
                {
                    cancellation.ThrowIfCancellationRequested();
                    long begin = Stopwatch.GetTimestamp();
                    try
                    {
                        compiled.Add(part.Device.Backend.Compile(part.Slice.Program, cancellation));
                        compilation[compiled.Count - 1] = Stopwatch.GetElapsedTime(begin);
                    }
                    catch (RegionUnavailableException failure)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var target = part.Device.Backend.Target;
                        attempts.Add(RegionAttempt.Rejected(part.Slice.First, part.Slice.Program, target, failure, begin));
                        if (!failed.Contains(target)) failed.Add(target);
                        // An unprobed provider may be missing altogether. A verified provider can
                        // still compile another shape, operation or fusion in the same execution.
                        if (!part.Device.Calibrated) candidates.Remove(part.Device);
                        else if (rejected.Count >= MaxParts)
                            throw new NotSupportedException("Region compilation retry budget exhausted.");
                        else rejected.Add(new(target, part.Slice.First, part.Slice.Program.Steps.Length));
                        break;
                    }
                }
                if (compiled.Count != route.Length) continue;
                return Run(region, inputs, last, route, compiled, failed.ToImmutable(),
                    attempts, compilation, started, cancellation);
            }
            finally
            {
                foreach (var program in compiled) program.Dispose();
            }
        }
        throw new NotSupportedException("No device satisfies the requested policy.");
    }

    internal static int[] LastUses(TensorRegion region)
    {
        int[] last = new int[region.Values.Length];
        Array.Fill(last, -1);
        for (int i = 0; i < region.Steps.Length; i++)
            foreach (int id in region.Steps[i].Inputs) last[id] = i;
        foreach (int id in region.Outputs) last[id] = region.Steps.Length;
        return last;
    }

    private Route[] Choose(TensorRegion region, List<RegionDevice> devices, int[] last,
        HashSet<Rejection> rejected, CancellationToken ct)
    {
        int count = region.Steps.Length;
        // Limit search to 256 boundaries, at most 16 adjacent blocks per slice and the whole graph.
        int stride = (count + 255) / 256;
        int blocks = (count + stride - 1) / stride;
        var best = new Route?[blocks + 1];
        for (int boundary = 1; boundary <= blocks; boundary++)
        {
            int end = Math.Min(boundary * stride, count);
            if (region.IsPairedResult(end)) continue;
            for (int from = Math.Max(0, boundary - MaxSpan); from < boundary; from++)
            {
                ct.ThrowIfCancellationRequested();
                if (from != 0 && best[from] == null) continue;
                if (SliceOf(region, last, from * stride, end, ct) is { } part)
                    Consider(part, best[from], boundary);
            }
        }
        if (blocks > MaxSpan)
            Consider(new(region, [.. Enumerable.Range(0, region.InputCount)], region.Outputs, 0), null, blocks);
        var selected = best[blocks] ?? throw new NotSupportedException("No feasible region placement.");
        var route = new Route[selected.Count];
        for (Route? node = selected; node != null; node = node.Previous) route[node.Count - 1] = node;
        return route;

        void Consider(Slice slice, Route? prev, int index)
        {
            int parts = (prev?.Count ?? 0) + 1;
            if (parts > MaxParts) return;
            foreach (var hardware in devices)
            {
                var implementation = hardware.Backend.Bind(slice.Program);
                if (slice.Program.HasVariableOutputs && !implementation.SupportsVariableOutputs) continue;
                if (implementation.Target.Processor != hardware.Backend.Target.Processor) continue;
                var device = ReferenceEquals(implementation, hardware.Backend)
                    ? hardware : hardware with { Backend = implementation };
                if (!TrainingPhasePolicy.AllowsRegion(device.Backend, slice.Program)) continue;
                long bytes = device.Backend.RequiredBytes(slice.Program);
                if (bytes < slice.Program.TensorBytes || bytes > slice.Program.TensorBudget || bytes > device.AvailableBytes ||
                    rejected.Contains(new(device.Backend.Target, slice.First, slice.Program.Steps.Length)) ||
                    device.Estimate(slice.Program) is not { } cost) continue;
                var candidate = new RegionCandidate(device.Backend.Target, cost, bytes, device.AvailableBytes);
                if (candidate.Score(_energyWeight) is not { } score) continue;
                long total = checked(score + (prev?.Total ?? 0));
                var current = best[index];
                if (current == null || total < current.Total || total == current.Total && parts < current.Count)
                    best[index] = new(prev, slice, device, cost, total, parts);
            }
        }
    }

    internal static Slice? SliceOf(TensorRegion region, int[] last, int start, int end, CancellationToken ct,
        ImmutableArray<int> previousPorts = default)
    {
        if (previousPorts.IsDefault && start == 0 && end == region.Steps.Length)
            return new(region, [.. Enumerable.Range(0, region.InputCount)], region.Outputs, 0);
        int first = region.InputCount + start;
        var inputs = new Dictionary<int, int>();
        var outputs = new List<int>();
        for (int i = start; i < end; i++)
        {
            foreach (int id in region.Steps[i].Inputs)
                if (id < first) inputs.TryAdd(id, inputs.Count);
            int slot = region.InputCount + i;
            if (last[slot] >= end) outputs.Add(slot);
        }
        if (outputs.Count is 0 or > TensorRegion.MaximumOutputs || inputs.Count > TensorRegion.MaximumInputs)
            return null;
        // Immediate predecessor references for immutable inputs are position-bound.
        // Preserve the same tensor's slot where possible without changing the order of operands.
        if (!previousPorts.IsDefaultOrEmpty)
        {
            var slots = new int[inputs.Count];
            foreach (var (id, index) in inputs) slots[index] = id;
            for (int i = 0; i < Math.Min(previousPorts.Length, slots.Length); ++i)
            {
                if (!inputs.TryGetValue(previousPorts[i], out int old) || old == i) continue;
                (slots[i], slots[old]) = (slots[old], slots[i]);
                inputs[slots[i]] = i;
                inputs[slots[old]] = old;
            }
        }
        int Local(int id) => id < first ? inputs[id] : inputs.Count + id - first;
        var steps = new RegionStep[end - start];
        for (int i = start; i < end; i++)
        {
            var step = region.Steps[i];
            steps[i - start] = step with
            {
                Inputs = [.. step.Inputs.Select(Local)],
                SourceIndex = step.SourceIndex < 0 ? i : step.SourceIndex,
                IsIntermediate = step.IsIntermediate || last[region.InputCount + i] < region.Steps.Length
            };
        }
        var ports = inputs.OrderBy(kv => kv.Value).Select(kv => kv.Key).ToImmutableArray();
        var program = new TensorRegion(ports.Select(id => region.Values[id]).ToArray(), steps,
            outputs.Select(Local).ToArray(), region.TensorBudget, ct,
            ports.Select(region.OperandRole).ToArray()) { Phase = region.Phase };
        return new(program, ports, [.. outputs], start);
    }

    private static RegionResult Run(TensorRegion region, IReadOnlyList<byte[]> inputs, int[] last,
        Route[] route, List<ICompiledRegion> compiled, ImmutableArray<ExecutionTarget> failed,
        ImmutableArray<RegionAttempt>.Builder attempts, TimeSpan[] compilation, long started, CancellationToken ct)
    {
        var buffers = new byte[]?[region.Values.Length];
        var shapes = region.HasVariableOutputs ? new ImmutableArray<long>[region.Values.Length] : null;
        for (int i = 0; i < inputs.Count; i++) buffers[i] = inputs[i];
        var placements = ImmutableArray.CreateBuilder<RegionPlacement>(route.Length);
        for (int part = 0; part < route.Length; part++)
        {
            ct.ThrowIfCancellationRequested();
            long begin = Stopwatch.GetTimestamp();
            var slice = route[part].Slice;
            var data = slice.Inputs.Select(Read).ToArray();
            var results = slice.Program.RunChecked(compiled[part], data, ct, out var dimensions);
            for (int i = 0; i < results.Length; i++)
            {
                int slot = slice.Outputs[i];
                if (!dimensions.IsEmpty) shapes![slot] = dimensions[i];
                buffers[slot] = results[i];
            }
            int end = slice.First + slice.Program.Steps.Length;
            foreach (int id in slice.Inputs)
                if (last[id] < end) buffers[id] = null;
            var attempt = RegionAttempt.Completed(slice.First, slice.Program, route[part].Device.Backend.Target,
                compiled[part], data.Sum(v => v.LongLength), results.Sum(v => v.LongLength),
                compilation[part], Stopwatch.GetElapsedTime(begin));
            attempts.Add(attempt);
            placements.Add(new(slice.First, end - slice.First, attempt.Planned, attempt.InputBytes, attempt.OutputBytes,
                route[part].Cost, attempt.Execution));
        }
        var target = placements.All(p => p.Target == placements[0].Target) ? placements[0].Target :
            new ExecutionTarget(Processor.Unverified, "Multiple");
        RegionDiagnostics.Record(attempts);
        return new RegionResult([.. region.Outputs.Select(Read)], target, Stopwatch.GetElapsedTime(started), failed)
        {
            OutputDimensions = shapes == null ? [] :
                [.. region.Outputs.Select(id => shapes[id].IsDefault ? region.Values[id].Dimensions : shapes[id])],
            Placements = placements.MoveToImmutable(),
            Attempts = attempts.ToImmutable()
        };

        byte[] Read(int id) => buffers[id] ?? throw new InvalidDataException("Missing intermediate tensor.");
    }
}
