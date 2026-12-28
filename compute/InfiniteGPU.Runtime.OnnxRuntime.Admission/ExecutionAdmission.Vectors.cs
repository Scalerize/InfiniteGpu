using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

internal sealed partial class ExecutionAdmission
{
    private CpuVectorProgram? _vectors;
    private bool _executedVectors;

    // Called only for a CPU placement, after admission and before creating a native session.
    // Once we begin execution the caller must propagate any failure without replaying the graph.
    internal OnnxInferenceResult? TryExecuteVectors(IReadOnlyList<NamedOnnxValue> inputs, int threads,
        InferenceTrace trace, CancellationToken token)
    {
        if (_lastShapes == null || _outputLimits == null || CommonModel == null ||
            _vectors == null || _checks == null || !_vectors.Prefer(threads, _executedVectors)) return null;
        token.ThrowIfCancellationRequested();
        var feeds = _checks.Borrow(inputs);
        if (feeds == null) return null;
        long incoming = 0;
        for (int i = 0; i < inputs.Count; ++i) incoming += CheckedRegion.Buffer(inputs[i]).Length;

        trace.Executing();
        long started = Stopwatch.GetTimestamp();
        var values = _vectors.Execute(feeds, token);
        var elapsed = Stopwatch.GetElapsedTime(started);
        var outputs = new OnnxInferenceOutput[values.Length];
        long outgoing = 0;
        for (int i = 0; i < outputs.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            var dimensions = _outputLimits[i].Dimensions.Select(static n => checked((int)n)).ToArray();
            outputs[i] = new(_model.Graph.Output[i].Name, "float32", dimensions, values[i]);
            outgoing += (long)values[i].Length * sizeof(float);
        }
        _executedVectors = true;
        return trace.Finish(new(outputs) { WorkingBytes = Peak, ComputeSeconds = elapsed.TotalSeconds },
            true, incoming, outgoing, managed: true);
    }
}
