using System.Collections.Immutable;
using System.Diagnostics;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.MobileProvider;

/// <summary>Local evidence and fresh backend factory. Only synthetic data may be run more than once.</summary>
public sealed class PhoneAcceleration
{
    internal const long SharedBudget = 64L << 20;
    // Three synthetic frames, the real frame, two compiled programs and their staging copies.
    private const int ProbeCopies = 8;
    private const int Trials = 3;
    private readonly HashSet<ExecutionTarget> _verified;
    private readonly Func<TensorRegion, Func<bool>, IEnumerable<IRegionBackend>> _resolve;
    private readonly Func<bool> _available;

    internal PhoneAcceleration(IEnumerable<ExecutionTarget> verified,
        Func<TensorRegion, Func<bool>, IEnumerable<IRegionBackend>> resolve, Func<bool> available)
    {
        _verified = verified.Where(t => t.Processor is Processor.Gpu or Processor.Npu && t.Index >= 0)
            .Distinct().Take(8).ToHashSet();
        _resolve = resolve;
        _available = available;
    }

    internal bool Verified(Processor processor) => _verified.Any(t => t.Processor == processor);
    internal PhoneAcceleration Restrict(IEnumerable<ExecutionTarget> targets) =>
        new(_verified.Intersect(targets), _resolve, _available);
    internal ExecutionTarget[] Granted(KernelLimits limits) =>
        _verified.Where(target => limits.Permits(target.Processor)).ToArray();

    internal static bool Permitted(Processor processor, HardwareCapabilitiesDto offer, AutomaticOnnxDto? grant)
    {
        if (!offer.AutomaticOnnx || offer.Engines is not { PortableRegions: true, UnifiedMemory: true,
            AcceleratorsAllowed: true, Limits: { RamBytes: >= SharedBudget } limits } profile ||
            offer.AvailableRamBytes < SharedBudget) return false;
        return processor switch
        {
            Processor.Gpu => grant?.Gpu == true && profile.GpuVerified &&
                limits.VideoMemoryBytes == SharedBudget && offer.AvailableVideoMemoryBytes >= SharedBudget,
            Processor.Npu => grant?.Npu == true && offer.NpuVerified,
            _ => false
        };
    }

    internal RegionResult? TryExecute(TensorRegion region, byte[][] inputs, HardwareCapabilitiesDto offer,
        AutomaticOnnxDto? grant, CancellationToken ct, IRegionBackend? reference = null)
        => region.Phase != RegionPhase.Inference && !offer.LogicalRegionPhases
            ? null : TryExecute(region, inputs, KernelLimits.For(offer, grant), ct, reference);

    internal RegionResult? TryExecute(TensorRegion region, byte[][] inputs, KernelLimits policy,
        CancellationToken ct, IRegionBackend? reference = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!CanAccelerate(region) ||
            region.Steps.Length > WorkerEngineProfileDto.PortableSteps ||
            region.TensorBytes > SharedBudget / ProbeCopies || !_available() ||
            !_verified.Any(t => policy.Permits(t.Processor)))
            return null;

        // PhoneKernel has validated the real inputs, including indexed writes, before placement.
        // Both candidate programs must fit with room for their private workspace and convolution scratch.
        long deviceBudget = region.TensorBytes + (SharedBudget - ProbeCopies * region.TensorBytes) / 2
            - PhoneKernel.ConvolutionScratch(region);
        if (deviceBudget < region.TensorBytes) return null;

        // Two independent frames can be resident while comparing candidates. Keep the aggregate, CPU
        // reference, staging copies and expected outputs within the 64 MiB reservation.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        bool Allowed() => !limit.IsCancellationRequested && _available();
        ICompiledRegion? selected = null;
        ExecutionTarget chosen = default;
        TimeSpan compilationElapsed = default;
        RegionCandidate best;
        try
        {
            reference = (reference ?? OrtRegionBackend.Cpu(policy.Threads)).Bind(region);
            if (reference.Target.Processor != Processor.Cpu || !TrainingPhasePolicy.AllowsRegion(reference, region) ||
                !Fits(reference))
                return null;
            // Enumerate once per call. Unsupported shapes and unavailable drivers need no
            // reference frames. No accelerator is compiled until the CPU has been measured.
            using var candidates = _resolve(region, Allowed).Where(b => _verified.Contains(b.Target) &&
                policy.Permits(b.Target.Processor)).DistinctBy(b => b.Target).Take(_verified.Count).GetEnumerator();
            if (!candidates.MoveNext() || !Allowed()) return null;
            var data = new Sample[Trials];
            // Use signs only where both signs are in domain. A positive-only probe cannot catch
            // an omitted ReLU, wrong orientation or a bias read from the wrong operand.
            bool signed = region.Steps.All(s => s.Operation.Kind is not (OperationKind.Log or OperationKind.Sqrt
                or OperationKind.Div or OperationKind.Exp));
            var timings = new long[Trials];
            long start = Stopwatch.GetTimestamp();
            using (var cpu = reference.Compile(region, limit.Token))
            {
                long compile = Ticks(start);
                for (int pass = 0; pass < Trials; pass++)
                {
                    limit.Token.ThrowIfCancellationRequested();
                    if (!Allowed()) return null;
                    var values = PhoneProbeInputs.Create(region, pass, signed, limit.Token);
                    PhoneKernel.ValidateInputs(region, values, limit.Token);
                    var cpuInputs = Copy(values);
                    start = Stopwatch.GetTimestamp();
                    var outputs = cpu.Run(cpuInputs, limit.Token);
                    timings[pass] = Ticks(start);
                    if (cpu.ObservedTarget != reference.Target || !Same(cpuInputs, values) ||
                        outputs.IsDefault || outputs.Length != region.Outputs.Length) return null;
                    for (int i = 0; i < outputs.Length; i++)
                        PhoneKernel.Validate(outputs[i], region.Values[region.Outputs[i]], limit.Token);
                    data[pass] = new(values, outputs);
                }
                best = Measured(reference.Target, region.TensorBytes, compile, timings);
            }

            // A lease has one payload. Compile can borrow an existing program, in which case
            // only the actual borrow is charged. Never carry a cold rejection to a later lease.
            // The median ignores a single timing outlier. Prune only when even the best
            // possible median cannot beat the current selection, including compilation.
            bool Competitive(long elapsed) => elapsed < best.Cost.ComputeTicks + best.Cost.CompilationTicks;
            do
            {
                if (!Allowed()) break;
                var backend = candidates.Current;
                ICompiledRegion? compiled = null;
                try
                {
                    start = Stopwatch.GetTimestamp();
                    var bound = backend.Bind(region);
                    if (bound.Target != backend.Target || !Fits(bound)) continue;
                    compiled = bound.Compile(region, limit.Token);
                    long compilation = Ticks(start);
                    if (!Competitive(compilation)) continue;
                    bool matches = true;
                    int pass = 0;
                    foreach (var sample in data)
                    {
                        limit.Token.ThrowIfCancellationRequested();
                        if (!Allowed()) { matches = false; break; }
                        var probe = Copy(sample.Inputs);
                        start = Stopwatch.GetTimestamp();
                        var actual = compiled.Run(probe, limit.Token);
                        timings[pass++] = Ticks(start);
                        if (pass == 2 && !Competitive(compilation + Math.Min(timings[0], timings[1])) ||
                            compiled.ObservedTarget != backend.Target ||
                            !Same(probe, sample.Inputs) ||
                            actual.IsDefault || !Same(actual.AsSpan(), sample.Expected.AsSpan()))
                        {
                            matches = false;
                            break;
                        }
                    }
                    // Run includes the backend's packing, copies, synchronization and readback.
                    // The defensive test-only clone above does not occur during the real run.
                    if (!matches || compiled.ObservedTarget != backend.Target || !Allowed()) continue;
                    // This exact compiled instance has just passed all frames for this phase.
                    // Do not export the measurement, or apply it to a different region or phase.
                    if (region.Phase != RegionPhase.Inference)
                    {
                        var measured = region.Phase switch
                        {
                            RegionPhase.Forward => TrainingCapabilities.Forward,
                            RegionPhase.Backward => TrainingCapabilities.Backward,
                            _ => TrainingCapabilities.None
                        };
                        if (!TrainingPhasePolicy.Allows(backend.Target.Processor, measured, measured)) continue;
                    }
                    var candidate = Measured(backend.Target, region.TensorBytes, compilation, timings);
                    if (RegionPlanner.Select([best, candidate], new(null, true))?.Target != backend.Target) continue;
                    selected?.Dispose();
                    selected = compiled;
                    chosen = backend.Target;
                    compilationElapsed = TimeSpan.FromTicks(compilation);
                    best = candidate;
                    compiled = null;
                }
                catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
                {
                    // A probe failed before any customer input was submitted.
                    ct.ThrowIfCancellationRequested();
                }
                finally { compiled?.Dispose(); }
            } while (Allowed() && candidates.MoveNext());
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
        {
            // Typed synthetic inputs may violate a graph-specific domain constraint. No customer data
            // has been executed. Let the original CPU implementation validate the actual frame.
            selected?.Dispose();
            ct.ThrowIfCancellationRequested();
            return null;
        }
        catch { selected?.Dispose(); throw; }
        using (selected)
        {
            ct.ThrowIfCancellationRequested();
            if (selected == null || !Allowed()) return null;
            // The four-second qualification window ends here. The original job deadline,
            // resource availability and cancellation still apply while running its payload.
            limit.CancelAfter(Timeout.InfiniteTimeSpan);
            if (!Allowed()) return null;
            // Do not catch a real dispatch failure as a probe failure. The lease must fail without replay.
            long started = Stopwatch.GetTimestamp();
            var outputs = selected.Run(inputs, ct);
            ct.ThrowIfCancellationRequested();
            if (selected.ObservedTarget != chosen || outputs.IsDefault ||
                outputs.Length != region.Outputs.Length || !Allowed()) throw new InvalidDataException();
            for (int i = 0; i < outputs.Length; i++)
                PhoneKernel.Validate(outputs[i], region.Values[region.Outputs[i]], ct);
            var elapsed = Stopwatch.GetElapsedTime(started);
            var attempt = RegionAttempt.Completed(0, region, chosen, selected, inputs.Sum(t => t.LongLength),
                outputs.Sum(t => t.LongLength), compilationElapsed, elapsed);
            return new(outputs, chosen, elapsed, []) { Attempts = [attempt] };
        }

        bool Fits(IRegionBackend backend)
        {
            long bytes = backend.RequiredBytes(region);
            return bytes >= region.TensorBytes && bytes <= deviceBudget;
        }
    }

    private sealed record Sample(byte[][] Inputs, ImmutableArray<byte[]> Expected);

    // Keep clock units consistent with the desktop planner. The CPU and all accelerators
    // are scored on the same three frames, including transfer and setup on this lease.
    internal static bool CanAccelerate(TensorRegion region) =>
        !region.RequiresManaged && !region.HasVariableOutputs && !region.HasRandomDraws &&
        (region.Phase == RegionPhase.Inference ||
            region.Phase is RegionPhase.Forward or RegionPhase.Backward &&
            region.Values.All(static v => v.Type == ScalarType.Float32));

    internal static RegionCandidate Measured(ExecutionTarget target, long bytes, long setup, Span<long> timings)
    {
        timings.Sort();
        if (timings.Length != Trials || timings[0] <= 0 || setup < 0 || setup > long.MaxValue - timings[^1] ||
            bytes is <= 0 or > SharedBudget)
            throw new InvalidDataException("Invalid device measurement.");
        return new(target, new(timings[Trials / 2], setup, 0, 0, 3 * bytes, 0), bytes, SharedBudget);
    }

    private static long Ticks(long start) => Math.Max(1L, Stopwatch.GetElapsedTime(start).Ticks);

    private static byte[][] Copy(byte[][] sample) => [.. sample.Select(input => (byte[])input.Clone())];

    private static bool Same(ReadOnlySpan<byte[]> actual, ReadOnlySpan<byte[]> expected)
    {
        if (actual.Length != expected.Length) return false;
        for (int i = 0; i < expected.Length; i++)
            if (!actual[i].AsSpan().SequenceEqual(expected[i])) return false;
        return true;
    }
}
