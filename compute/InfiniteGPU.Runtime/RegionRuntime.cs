using System.Collections.Immutable;
using System.Diagnostics;

namespace InfiniteGPU.Runtime;

public enum Processor { Cpu, Gpu, Npu, Unverified }

public readonly record struct ExecutionTarget(Processor Processor, string Provider, int Index = 0);
public readonly record struct ExecutionPolicy(Processor? Required, bool AcceleratorsAllowed);

/// <summary>
/// A settled remote call. Payload sizes include graph and NPY headers, excluding retries and rejected copies.
/// The metered processor comes from the authenticated receipt. It is not a local observation.
/// </summary>
public readonly record struct DelegatedExecution(int Sequence, int StepCount, RegionPhase Phase,
    Processor MeteredProcessor, bool OwnDevice, bool Reassigned, long UploadedBytes,
    long DownloadedBytes, long DirectBytes, TimeSpan RoundTrip);

public sealed record RegionResult(ImmutableArray<byte[]> Tensors, ExecutionTarget Target,
    TimeSpan Elapsed, ImmutableArray<ExecutionTarget> Unavailable)
{
    public ImmutableArray<RegionPlacement> Placements { get; init; } = [];
    public ImmutableArray<RegionAttempt> Attempts { get; init; } = [];
    public DelegatedExecution? Delegation { get; init; }
    /// <summary>Actual port shapes for calls with data-dependent outputs, otherwise empty.</summary>
    public ImmutableArray<ImmutableArray<long>> OutputDimensions { get; init; } = [];

    public ExecutionTarget ObservedTarget
    {
        get
        {
            ExecutionTarget? target = null;
            foreach (var attempt in Attempts)
            {
                if (attempt.Outcome != RegionOutcome.Executed) continue;
                if (target.HasValue && target != attempt.Observed) return RegionAttempt.Unknown;
                target = attempt.Observed;
            }
            return target ?? RegionAttempt.Unknown;
        }
    }
}

/// <summary>A backend must either execute the entire region on its stated target or signal unavailability.</summary>
public interface IRegionBackend
{
    ExecutionTarget Target { get; }
    bool SupportsVariableOutputs => false;
    /// <summary>Select the concrete implementation on this device before compilation and accounting.</summary>
    IRegionBackend Bind(TensorRegion region) => this;
    TrainingCapabilities Training => TrainingCapabilities.None;
    InfiniteGPU.Contracts.Models.TrainingRegionTimingsDto? TrainingTimings => null;
    long RequiredBytes(TensorRegion region) => region.TensorBytes;
    ICompiledRegion Compile(TensorRegion region, CancellationToken cancellation);
}

/// <summary>Private, bounded cache for a single execution session. The capacity check must not open a native session.</summary>
public interface IRegionProgramCache : IRegionBackend
{
    bool CanRetain(TensorRegion region, CancellationToken cancellation);
}

public interface ICompiledRegion : IDisposable
{
    /// <summary>Absent when the runtime cannot confirm physical placement. Consult after a successful run.</summary>
    ExecutionTarget? ObservedTarget => null;
    ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken cancellation);

    ImmutableArray<byte[]> RunWithDimensions(IReadOnlyList<byte[]> inputs, CancellationToken cancellation,
        out ImmutableArray<ImmutableArray<long>> dimensions)
    {
        dimensions = [];
        return Run(inputs, cancellation);
    }
}

public sealed class RegionUnavailableException(ExecutionTarget target, Exception? inner = null,
    RegionOutcome reason = RegionOutcome.CompilationUnavailable)
    : Exception("The execution target cannot run the requested region.", inner)
{
    public ExecutionTarget Target { get; } = target;
    public RegionOutcome Reason { get; } = reason != RegionOutcome.Executed && Enum.IsDefined(reason)
        ? reason : throw new ArgumentOutOfRangeException(nameof(reason));
}

public interface IRegionExecutor
{
    RegionResult Execute(TensorRegion region, IReadOnlyList<byte[]> inputs, ExecutionPolicy policy,
        CancellationToken cancellation);
}

/// <summary>Backends are ordered by the host after local capability and cost assessment.</summary>
public sealed class RegionRuntime : IRegionExecutor
{
    private readonly ImmutableArray<IRegionBackend> _engines;

    /// <summary>Execute only built-in C# kernels. No native session or custom library can be opened.</summary>
    public static RegionRuntime ManagedOnly { get; } = new([new ManagedCpu(null, false)]);

    public RegionRuntime(IEnumerable<IRegionBackend> backends)
    {
        _engines = [.. backends];
        if (_engines.Length == 0 || _engines.Select(engine => engine.Target).Distinct().Count() != _engines.Length)
            throw new ArgumentException("Expected unique execution targets.", nameof(backends));
    }

    public RegionResult Execute(TensorRegion region, IReadOnlyList<byte[]> inputs, ExecutionPolicy policy,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (inputs.Count != region.InputCount) throw new InvalidDataException("Input count mismatch.");
        for (int i = 0; i < inputs.Count; i++)
            if (inputs[i].Length != region.Values[i].Bytes) throw new InvalidDataException("Input extent mismatch.");

        var failures = ImmutableArray.CreateBuilder<ExecutionTarget>();
        var attempts = ImmutableArray.CreateBuilder<RegionAttempt>();
        long started = Stopwatch.GetTimestamp();
        foreach (var engine in _engines)
        {
            var backend = engine.Bind(region);
            var target = backend.Target;
            if (region.HasVariableOutputs && !backend.SupportsVariableOutputs) continue;
            // An explicit local diagnostic can check a generic NNAPI accelerator numerically.
            // It is never a candidate for automatic placement or training.
            bool diagnostic = region.Phase == RegionPhase.Inference &&
                policy.Required == Processor.Unverified && target.Processor == Processor.Unverified;
            if (!diagnostic && !TrainingPhasePolicy.AllowsRegion(backend, region) ||
                policy.Required.HasValue && target.Processor != policy.Required ||
                !policy.AcceleratorsAllowed && target.Processor != Processor.Cpu) continue;
            cancellation.ThrowIfCancellationRequested();
            ICompiledRegion compiled;
            long begin = Stopwatch.GetTimestamp();
            try { compiled = backend.Compile(region, cancellation); }
            catch (RegionUnavailableException failure)
            {
                cancellation.ThrowIfCancellationRequested();
                attempts.Add(RegionAttempt.Rejected(0, region, target, failure, begin));
                failures.Add(target);
                continue;
            }
            // Never replay work that may have started. Scheduler retries require a separate idempotency decision.
            using (compiled)
            {
                var compilation = Stopwatch.GetElapsedTime(begin);
                begin = Stopwatch.GetTimestamp();
                var results = region.RunChecked(compiled, inputs, cancellation, out var dimensions);
                var elapsed = Stopwatch.GetElapsedTime(begin);
                var attempt = RegionAttempt.Completed(0, region, target, compiled,
                    inputs.Sum(v => v.LongLength), results.Sum(v => v.LongLength), compilation, elapsed);
                attempts.Add(attempt);
                RegionDiagnostics.Record(attempts);
                return new(results, target, Stopwatch.GetElapsedTime(started), failures.ToImmutable())
                {
                    OutputDimensions = dimensions,
                    Placements = [new(0, region.Steps.Length, target, attempt.InputBytes, attempt.OutputBytes,
                        default, elapsed)],
                    Attempts = attempts.ToImmutable()
                };
            }
        }
        throw new NotSupportedException("No available execution target satisfies the region policy.");
    }
}
