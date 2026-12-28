using System.Diagnostics.Tracing;

namespace InfiniteGPU.Runtime;

/// <summary>Local EventPipe events, emitted only while a listener is attached. No tensors, paths or account IDs.</summary>
[EventSource(Name = "InfiniteGPU-Regions")]
public sealed class RegionDiagnostics : EventSource
{
    private static readonly RegionDiagnostics Log = new();

    private RegionDiagnostics() { }

    [NonEvent]
    public static void Record(IEnumerable<RegionAttempt> attempts)
    {
        if (!Log.IsEnabled()) return;
        foreach (var attempt in attempts)
        {
            Log.Attempt(attempt.FirstStep, attempt.StepCount, (int)attempt.Phase,
                (int)attempt.Planned.Processor, Provider(attempt.Planned.Provider),
                (int)attempt.Observed.Processor, Provider(attempt.Observed.Provider), (int)attempt.Outcome,
                attempt.InputBytes, attempt.OutputBytes, attempt.Compilation.Ticks, attempt.Execution.Ticks);
        }
    }

    [NonEvent]
    public static void RecordDelegation(int session, DelegatedExecution call, TensorRegion region)
    {
        if (!Log.IsEnabled()) return;
        Log.Delegated(call.Sequence, call.StepCount, (int)call.Phase, (int)call.MeteredProcessor,
            call.OwnDevice, call.Reassigned, call.UploadedBytes, call.DownloadedBytes, call.DirectBytes,
            call.RoundTrip.Ticks, session);
        if (!Log.IsEnabled(EventLevel.Verbose, EventKeywords.None)) return;
        for (int i = 0; i < region.Steps.Length; i++)
            Log.Operation(session, call.Sequence, i, Enum.GetName(region.Steps[i].Operation.Kind) ?? "Unknown");
    }

    [NonEvent]
    private static string Provider(string? name) => name switch
    {
        "CPUExecutionProvider" or "DmlExecutionProvider" or "OpenVINOExecutionProvider" or
        "VitisAIExecutionProvider" or "QNNExecutionProvider" or "Vulkan" or "NNAPI" or "LiteRT" or
        "ManagedCpu" or "ManagedCpu+ORT" or "DirectX12" or "TorchSharp" => name,
        _ => "Unverified"
    };

    [Event(1, Level = EventLevel.Informational)]
    private void Attempt(int first, int count, int phase, int plannedProcessor, string plannedProvider,
        int observedProcessor, string observedProvider, int outcome, long inputBytes, long outputBytes,
        long compilationTicks, long executionTicks) =>
        WriteEvent(1, first, count, phase, plannedProcessor, plannedProvider, observedProcessor,
            observedProvider, outcome, inputBytes, outputBytes, compilationTicks, executionTicks);

    [Event(2, Level = EventLevel.Informational)]
    private void Delegated(int sequence, int count, int phase, int meteredProcessor, bool own, bool reassigned,
        long uploadedBytes, long downloadedBytes, long directBytes, long roundTripTicks, int session) =>
        WriteEvent(2, sequence, count, phase, meteredProcessor, own, reassigned,
            uploadedBytes, downloadedBytes, directBytes, roundTripTicks, session);

    [Event(3, Level = EventLevel.Verbose)]
    private void Operation(int session, int sequence, int position, string name) =>
        WriteEvent(3, session, sequence, position, name);
}
