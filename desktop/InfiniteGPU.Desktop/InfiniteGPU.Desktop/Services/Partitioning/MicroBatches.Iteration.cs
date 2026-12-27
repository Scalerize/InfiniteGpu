using System;
using System.Linq;
using System.Threading;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class MicroBatches
{
    // One row owns all of its time steps. Verify an inductive invariant on the
    // loop-carried states. A shape match alone does not establish row ownership.
    private static void TraceIteration(OnnxGraph outer, NodeProto node, Flow[] outerFlow, bool[] dependencies,
        bool fromRows, long rows, int depth, CancellationToken token)
    {
        bool loop = node.OpType == "Loop";
        var frame = BoundedIteration.Inspect(outer, node, depth, token);
        if (frame.Batch > 0)
        {
            TraceBatchedScan(outer, node, outerFlow, dependencies, frame, fromRows, rows, depth, token);
            return;
        }
        var body = frame.Program;
        var signature = body.Model.Graph;
        var flow = new Flow[body.ValueCount];
        // The loop continuation is a predicate even if its body has no nested
        // If. Retain origin information after shape folding in that case too.
        var nested = loop ? new bool[body.ValueCount] : Dependencies(body);

        for (int i = 0; i < node.Input.Count; ++i)
        {
            if (i < frame.Offset)
            {
                if (node.Input[i].Length != 0 && dependencies[outer[node.Input[i]].Id]) throw Unsupported();
                continue;
            }
            // Carried inputs can depend on a prior step. Independent lexical
            // captures and the step index can still control nested branches.
            if (nested != null) nested[body[signature.Input[i].Name].Id] = fromRows;
            var value = node.Input[i].Length == 0 ? default : outerFlow[outer[node.Input[i]].Id];
            if (value == default) continue;
            if (value.Kind != Kind.Data) throw Unsupported();
            int scan = i - frame.Offset - frame.States;
            if (scan >= 0)
            {
                long time = frame.InputAxes[scan];
                if (time == value.Position) throw Unsupported();
                if (time < value.Position) value = value with { Position = value.Position - 1 };
            }
            flow[body[signature.Input[i].Name].Id] = value;
        }
        foreach (var capture in signature.Input.Skip(node.Input.Count))
        {
            flow[body[capture.Name].Id] = outerFlow[outer[capture.Name].Id];
            if (nested != null) nested[body[capture.Name].Id] = dependencies[outer[capture.Name].Id];
        }

        int stop = loop ? StableStop.Find(outer, node, frame) : -1;
        Trace(body, flow, rows, false, depth + 1, token, stop, nested);
        if (loop && (flow[body.Results[0].Id] != default || stop < 0 && nested![body.Results[0].Id]))
            throw Unsupported();
        for (int i = 0; i < node.Output.Count; ++i)
        {
            var value = flow[body.Results[i + (loop ? 1 : 0)].Id];
            if (i < frame.States)
            {
                // In particular a captured row may not overwrite a shared scalar.
                if (value != flow[body[signature.Input[i + frame.Offset].Name].Id])
                    throw Unsupported();
            }
            else if (value.Kind == Kind.Data)
            {
                if (frame.OutputAxes[i - frame.States] <= value.Position)
                    value = value with { Position = value.Position + 1 };
            }
            else if (value != default) throw Unsupported();

            if (node.Output[i].Length == 0) throw Unsupported();
            var result = outer[node.Output[i]];
            CheckAxis(result, value, rows);
            outerFlow[result.Id] = value;
        }
    }

    private static void TraceBatchedScan(OnnxGraph outer, NodeProto node, Flow[] outerFlow, bool[] dependencies,
        BoundedIteration.Frame frame, bool fromRows, long rows, int depth, CancellationToken token)
    {
        if (fromRows && frame.Batch != rows) throw Unsupported();
        Flow required = fromRows ? new(Kind.Data, 0) : default;
        foreach (var name in node.Input)
            if (name.Length != 0 && outerFlow[outer[name].Id] != required) throw Unsupported();
        // Only explicit states, sequences and lengths are sliced by Scan-8 itself.
        // An implicit capture sees the entire tensor and may not vary with the batch.
        var body = frame.Program;
        foreach (var capture in body.Model.Graph.Input.Skip(node.Input.Count - 1))
            if (dependencies[outer[capture.Name].Id] || outerFlow[outer[capture.Name].Id] != default) throw Unsupported();
        Trace(body, new Flow[body.ValueCount], rows, false, depth + 1, token, dependencies: Dependencies(body));
        foreach (var name in node.Output)
        {
            if (name.Length == 0) throw Unsupported();
            var result = outer[name];
            CheckAxis(result, required, rows);
            outerFlow[result.Id] = required;
        }
    }
}
