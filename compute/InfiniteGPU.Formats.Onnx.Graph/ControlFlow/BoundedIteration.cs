using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Keep recurrence atomic. Bound the trip count and validate the shape of the state at both ends.</summary>
internal static class BoundedIteration
{
    private const int MaxIterations = 4096;

    internal static bool HasBody(NodeProto node) =>
        node.Input.Count > 0 && node.Attribute.Count(a => a.G != null && a.Name == "body") == 1 &&
        node.Attribute.All(a => a.Graphs.Count == 0 && a.T == null && a.Tensors.Count == 0 &&
            (a.G == null || a.Name == "body"));

    internal static (TensorLayout[] Outputs, long Bytes, double Work) Analyze(
        OnnxGraph outer, NodeProto node, TensorLayout?[] inputs, List<TensorEdge> dependencies, int depth,
        CancellationToken token)
    {
        var frame = Describe(outer, node, inputs, dependencies, depth, token);
        var cost = new StageWindow(frame.Program);
        cost.Measure(0, frame.Program.Nodes.Length);
        cost.IncludeOriginalFeeds();
        long bytes = checked(cost.RuntimePeak - frame.CapturedBytes + frame.Outputs.Sum(t => t.ByteCount));
        if (frame.Batch > 0)
        {
            // Scan-8 keeps an independent pair of state buffers and input/output
            // iterators per batch row, even though its body runs one row at a time.
            bytes = checked(bytes + frame.Batch * (64 + 256L * frame.States));
            for (int i = 0; i < frame.States; ++i) bytes = checked(bytes + frame.Outputs[i].ByteCount * 2);
        }
        return (frame.Outputs, bytes, frame.Program.TotalWork * frame.Trips);
    }

    // Both the liveness estimate and the proof of independent batch rows need the
    // exact same body declarations, lexical captures, axes and iteration bound.
    internal sealed record Frame(OnnxGraph Program, int Offset, int States, long Trips, long CapturedBytes,
        long[] InputAxes, long[] OutputAxes, TensorLayout[] Outputs, long Batch);

    internal static Frame Inspect(OnnxGraph outer, NodeProto node, int depth, CancellationToken token)
    {
        var inputs = new TensorLayout?[node.Input.Count];
        for (int i = 0; i < inputs.Length; ++i)
            if (node.Input[i].Length != 0) inputs[i] = outer[node.Input[i]].Layout;
        return Describe(outer, node, inputs, [], depth, token);
    }

    private static Frame Describe(OnnxGraph outer, NodeProto node, TensorLayout?[] inputs,
        List<TensorEdge> dependencies, int depth, CancellationToken token)
    {
        if (depth >= 8 || !HasBody(node) || node.Domain is not ("" or "ai.onnx")) throw Unsupported();
        bool loop = node.OpType == "Loop";
        var body = node.Attribute.Single(a => a.G != null).G;
        // Scan-8 consumes [batch, time, ...]. Its leading optional sequence
        // lengths are a control input and never a positional argument to the body.
        bool batchScan = !loop && outer.Key(node).Version == 8;
        int skip = batchScan ? 1 : 0;
        int offset = loop ? 2 : skip;
        long batch = 0;
        int outputOffset = loop ? 1 : 0;
        if (body.Input.Count != inputs.Length - skip || body.Output.Count != node.Output.Count + outputOffset ||
            body.Input.Count < offset - skip || node.Output.Count == 0) throw Unsupported();
        var declarations = new Dictionary<string, TensorLayout>(StringComparer.Ordinal);
        long trips;
        int states;
        if (loop)
        {
            if (node.Attribute.Count != 1 || inputs[0] is not { ElementType: 7, Integers: [long count] } ||
                count < 0 || count > MaxIterations || inputs[0]!.Value.Dimensions.Length != 0 ||
                inputs[1] is { } condition && (condition.ElementType != 9 || condition.Dimensions.Length != 0))
                throw Unsupported();
            trips = count;
            states = inputs.Length - offset;
            declarations.Add(body.Input[0].Name, new(7, []) { Counter = new IterationIndex(count) });
            declarations.Add(body.Input[1].Name, new(9, []));
        }
        else
        {
            if (outer.Key(node).Version < 8 ||
                node.Attribute.SingleOrDefault(a => a.Name == "num_scan_inputs")?.I is not long scan ||
                scan < 1 || scan > inputs.Length - skip) throw Unsupported();
            states = inputs.Length - skip - (int)scan;
            if (batchScan && node.Attribute.SingleOrDefault(a => a.Name == "directions") is { } directions &&
                (directions.Ints.Count != scan || directions.Ints.Any(d => d is not (0 or 1)))) throw Unsupported();
            trips = -1;
        }
        if (states > node.Output.Count) throw Unsupported();
        var scanInputs = Axes("scan_input_axes", inputs.Length - states - offset);
        var scanOutputs = Axes("scan_output_axes", node.Output.Count - states);
        for (int i = offset; i < inputs.Length; ++i)
        {
            var input = inputs[i] ?? throw Unsupported();
            if (input.HasVariableSize) throw Unsupported();
            long[] shape = input.Dimensions;
            if (batchScan)
            {
                if (shape.Length < 1 || shape[0] <= 0 || batch != 0 && batch != shape[0]) throw Unsupported();
                batch = shape[0];
                shape = shape[1..];
            }
            if (i - offset >= states)
            {
                int axis = Normalize(scanInputs[i - states - offset], shape.Length);
                scanInputs[i - states - offset] = axis;
                if (trips < 0) trips = shape[axis];
                if (trips != shape[axis] || trips < 1) throw Unsupported();
                shape = [.. shape.AsSpan(0, axis), .. shape.AsSpan(axis + 1)];
            }
            // An iteration may change a control value even when its dimensions are invariant.
            if (!declarations.TryAdd(body.Input[i - skip].Name, new(input.ElementType, shape))) throw Unsupported();
        }
        long iterations = batchScan ? checked(trips * batch) : trips;
        if (iterations < 0 || iterations > MaxIterations / outer.Iterations) throw Unsupported();
        if (batchScan && inputs[0] is { } lengths &&
            (lengths.ElementType != 7 || lengths.Dimensions is not [long n] || n != batch ||
             lengths.HasVariableSize || lengths.Integers?.Any(size => size <= 0 || size > trips) == true))
            throw Unsupported();
        var inner = outer.CreateHeader();
        var view = inner.Graph = new GraphProto { Name = body.Name };
        view.Input.Add(body.Input);
        view.Initializer.Add(body.Initializer);
        view.SparseInitializer.Add(body.SparseInitializer);
        view.ValueInfo.Add(body.ValueInfo);
        view.Output.Add(body.Output);
        view.Node.Add(body.Node);
        var known = new HashSet<int>(dependencies.Select(v => v.Id));
        long captured = 0;
        foreach (var name in ConditionalBranches.Captures(body, depth + 1, token).Order(StringComparer.Ordinal))
        {
            if (!outer.TryResolve(name, out var capture)) throw Unsupported();
            if (known.Add(capture.Id)) dependencies.Add(capture);
            declarations.Add(name, capture.Layout);
            view.Input.Add(capture.Declaration);
            captured = checked(captured + capture.Layout.ByteCount);
        }
        var plan = new OnnxGraph(inner, declarations, new OnnxWeights(null), token, depth + 1,
            schemas: outer.Schemas, iterations: outer.Iterations * Math.Max(iterations, 1), shapes: outer.Shapes, target: outer.Target);
        if (loop && plan.Results[0].Layout is not { ElementType: 9, Dimensions.Length: 0 })
            throw Unsupported();
        var result = new TensorLayout[node.Output.Count];
        for (int i = 0; i < result.Length; i++)
        {
            var value = plan.Results[i + outputOffset].Layout;
            if (value.HasVariableSize) throw Unsupported();
            var dims = value.Dimensions;
            if (i < states)
            {
                var before = inputs[i + offset]!.Value;
                if (before.ElementType != value.ElementType || !dims.AsSpan().SequenceEqual(before.Dimensions.AsSpan(skip)))
                    throw Unsupported();
            }
            else
            {
                // A scan result needs an exact extent. Early exit is allowed for carried state only.
                if (loop && (inputs[1].HasValue && inputs[1]?.Integers is not [1] || !body.Node.Any(n => n.Domain is "" or "ai.onnx" &&
                    n.OpType == "Identity" && n.Input.Count == 1 && n.Input[0] == body.Input[1].Name &&
                    n.Output.Count == 1 && n.Output[0] == body.Output[0].Name))) throw Unsupported();
                int axis = Normalize(scanOutputs[i - states], dims.Length + 1);
                scanOutputs[i - states] = axis;
                if (dims.Length >= TensorLayout.MaxRank) throw Unsupported();
                dims = [.. dims.AsSpan(0, axis), trips, .. dims.AsSpan(axis)];
            }
            result[i] = new(value.ElementType, batchScan ? [batch, .. dims] : dims);
        }
        return new(plan, offset, states, iterations, captured, scanInputs, scanOutputs, result, batch);

        long[] Axes(string name, int count)
        {
            var axes = node.Attribute.SingleOrDefault(a => a.Name == name)?.Ints.ToArray();
            if (axes != null && axes.Length != count) throw Unsupported();
            return axes ?? new long[count];
        }
    }

    private static int Normalize(long axis, int rank)
    {
        if (axis < -rank || axis >= rank) throw Unsupported();
        return axis < 0 ? (int)axis + rank : (int)axis;
    }

    private static NotSupportedException Unsupported() =>
        new("The iteration requires a bounded trip count and shape-invariant state.");
}
