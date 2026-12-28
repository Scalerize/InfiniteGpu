using System.Diagnostics;
using InfiniteGPU.Desktop.Services.Isolation;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

/// <summary>One graph invocation, with at most one attempt per eligible device.</summary>
internal sealed class InferenceTrace(int steps = 1)
{
    private readonly List<RegionAttempt> _attempts = new(3);
    private WorkerDevice _target;
    private long _start;
    private long _run;
    private RegionOutcome _failure;

    internal static Processor ProcessorFor(DeviceKind kind) => kind switch
    {
        DeviceKind.Cpu => Processor.Cpu,
        DeviceKind.Gpu => Processor.Gpu,
        DeviceKind.Npu => Processor.Npu,
        _ => throw InferenceProtocol.Invalid()
    };

    internal void Begin(WorkerDevice target)
    {
        _target = target;
        _start = Stopwatch.GetTimestamp();
        _run = 0;
        _failure = RegionOutcome.MissingProvider;
    }

    internal bool CanRetryCompilation => _run == 0 &&
        _failure is RegionOutcome.CompilationUnavailable or RegionOutcome.PlacementNotVerified;

    internal void Compiling() => _failure = RegionOutcome.CompilationUnavailable;

    internal void Verifying() => _failure = RegionOutcome.PlacementNotVerified;

    internal void Executing()
    {
        _failure = RegionOutcome.ExecutionUnavailable;
        _run = Stopwatch.GetTimestamp();
    }

    internal void Reject(RegionOutcome? reason = null) =>
        Append(reason ?? _failure, RegionAttempt.Unknown, 0, 0);

    internal RegionOutcome RetryCpu(RegionOutcome? reason = null)
    {
        var failure = reason ?? _failure;
        Reject(failure);
        Begin(WorkerDevice.Cpu);
        return failure;
    }

    internal OnnxInferenceResult Finish(OnnxInferenceResult result, bool strictPlacement, long input, long output,
        bool managed = false)
    {
        if (managed && (_target.Kind != DeviceKind.Cpu || _run == 0)) throw InferenceProtocol.Invalid();
        var observed = managed ? new ExecutionTarget(Processor.Cpu, "ManagedCpu") :
            _target.Kind == DeviceKind.Cpu || strictPlacement ? _target.Target(ProcessorFor(_target.Kind)) : RegionAttempt.Unknown;
        Append(RegionOutcome.Executed, observed, input, output, managed);
        return result with
        {
            Device = observed.Processor switch { Processor.Gpu => "gpu", Processor.Npu => "npu", _ => "cpu" },
            Attempts = _attempts.AsReadOnly()
        };
    }

    private void Append(RegionOutcome outcome, ExecutionTarget observed, long input, long output,
        bool managed = false)
    {
        if (_start == 0 || _attempts.Count == 3) throw InferenceProtocol.Invalid();
        var end = Stopwatch.GetTimestamp();
        var planned = managed ? observed : _target.Target(ProcessorFor(_target.Kind));
        _attempts.Add(new(0, steps, RegionPhase.Inference, planned, observed, outcome, input, output,
            Stopwatch.GetElapsedTime(_start, _run == 0 ? end : _run),
            _run == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_run, end)));
        _start = 0;
    }
}
