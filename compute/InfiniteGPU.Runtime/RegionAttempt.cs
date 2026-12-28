using System.Diagnostics;

namespace InfiniteGPU.Runtime;

/// <summary>A bounded, non-sensitive reason. Never forward a native error message or model text.</summary>
public enum RegionOutcome
{
    Executed,
    CompilationUnavailable,
    MissingProvider,
    PlacementNotVerified,
    UnsupportedPhase,
    CapacityExceeded,
    ExecutionUnavailable
}

/// <summary>One attempted slice. Bytes count its host boundary, not a measured network transfer.</summary>
public readonly record struct RegionAttempt(
    int FirstStep, int StepCount, RegionPhase Phase,
    ExecutionTarget Planned, ExecutionTarget Observed, RegionOutcome Outcome,
    long InputBytes, long OutputBytes, TimeSpan Compilation, TimeSpan Execution)
{
    public static readonly ExecutionTarget Unknown = new(Processor.Unverified, "Unverified", -1);

    internal static RegionAttempt Rejected(int first, TensorRegion slice, ExecutionTarget planned,
        RegionUnavailableException failure, long started) =>
        new(first, slice.Steps.Length, slice.Phase, planned, Unknown, failure.Reason, 0, 0,
            Stopwatch.GetElapsedTime(started), TimeSpan.Zero);

    public static RegionAttempt Completed(int first, TensorRegion slice, ExecutionTarget planned,
        ICompiledRegion program, long inputs, long outputs, TimeSpan compilation, TimeSpan execution)
    {
        // The configured adapter alone proves nothing. The compiled implementation must
        // supply evidence for the same provider, processor and adapter after execution.
        var observed = program.ObservedTarget is { } actual && actual == planned &&
            actual.Processor is Processor.Cpu or Processor.Gpu or Processor.Npu ? actual : Unknown;
        return new(first, slice.Steps.Length, slice.Phase, planned, observed, RegionOutcome.Executed,
            inputs, outputs, compilation, execution);
    }
}
