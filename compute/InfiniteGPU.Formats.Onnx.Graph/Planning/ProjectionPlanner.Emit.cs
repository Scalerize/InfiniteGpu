using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Google.Protobuf;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed partial class ProjectionPlanner
{
    private int _serial;

    // Fixed-width identifiers make the protobuf size of a probe identical to the
    // eventual band. Existing user names (including graph feeds) always win.
    private string Next()
    {
        string name;
        do name = $"igt{++_serial:x8}";
        while (graph.TryResolve(name, out _) || _annotations.Contains(name));
        return name;
    }

    private static NodeProto Copy(NodeProto node, string output) => new()
    {
        Domain = node.Domain, OpType = node.OpType,
        Input = { node.Input }, Attribute = { node.Attribute }, Output = { output }
    };

    private string Emit(Projection projection, int first, int count, GraphProto target, OnnxWeights weights,
        string? localInput = null)
    {
        var op = Copy(projection.Node, Next());
        if (op is { Domain: "com.microsoft", OpType: "MatMulNBits" })
            for (int i = 0; i < op.Attribute.Count; ++i)
                if (op.Attribute[i].Name == "N")
                    op.Attribute[i] = new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "N", I = count };
        // Gemm already applies alpha to each product. Apply beta*C exactly once.
        if (op.OpType == "Gemm" && op.Input.Count == 3 && projection.Matrix is { } matrix && !matrix.IncludesBias(first))
            op.Input.RemoveAt(2);
        if (op.OpType is "Conv" or "QLinearConv" or "ConvInteger")
            for (int i = 0; i < op.Attribute.Count; i++)
                if (op.Attribute[i] is { Name: "group", I: > 1 })
                    op.Attribute[i] = new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "group", I = count };
        foreach (var part in projection.Parts)
        {
            if (part.Slot == 0 && localInput != null)
            {
                op.Input[0] = localInput;
                continue;
            }
            int offset = checked(first * part.Scale);
            int width = checked(count * part.Scale);
            string value;
            if (part.Tensor != null)
            {
                value = Next();
                target.Initializer.Add(weights.Band(graph.Weights, part.Tensor, value, part.Axis, offset, width));
                for (int i = part.Preparation.Count - 1; i >= 0; i--)
                {
                    var step = Copy(part.Preparation[i], Next());
                    step.Input[0] = value;
                    value = step.Output[0];
                    target.Node.Add(step);
                }
            }
            else value = Slice(target, op.Domain, op.Input[part.Slot], part.Axis, offset, width);
            op.Input[part.Slot] = value;
        }
        if (op.OpType == "Gather" && projection.OutputAxis < 0)
            return LookupRows(op, first, count, projection.Width, graph[projection.Node.Output[0]].Layout.ElementType, target);
        if (projection.NarrowTo != 0)
            for (int i = 0; i < op.Input.Count; i++)
                if (op.Input[i].Length != 0) op.Input[i] = Cast(target, op.Domain, op.Input[i], Next(), 1);
        target.Node.Add(op);
        return op.Output[0];
    }

    private string Slice(GraphProto target, string domain, string input, int axis, int offset, int width, int step = 1)
    {
        string value = Next();
        var slice = new NodeProto
        {
            OpType = "Slice", Domain = domain,
            Input = { input, Scalar(offset), Scalar(checked(offset + width)), Scalar(axis) },
            Output = { value }
        };
        if (step != 1) slice.Input.Add(Scalar(step));
        target.Node.Add(slice);
        return value;

        string Scalar(int number)
        {
            var raw = new byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(raw, number);
            var scalar = new TensorProto
            {
                Name = Next(), DataType = 7, Dims = { 1 }, RawData = UnsafeByteOperations.UnsafeWrap(raw)
            };
            target.Initializer.Add(scalar);
            return scalar.Name;
        }
    }

    private void Assemble(Projection projection, List<string> results, GraphProto target) =>
        Assemble(target, results, projection.Node.Output[0], projection.AssemblyDomain,
            projection.OutputAxis, projection.NarrowTo);

    private void Assemble(GraphProto target, List<string> results, string name, string domain,
        int outputAxis, int narrowTo = 0)
    {
        if (outputAxis >= 0)
        {
            target.Node.Add(new NodeProto
            {
                OpType = "Concat", Domain = domain, Input = { results }, Output = { name },
                Attribute = { new AttributeProto { Name = "axis", Type = AttributeProto.Types.AttributeType.Int, I = outputAxis } }
            });
            return;
        }
        // Keep the reduction deterministic, with bounded fan-in and logarithmic depth.
        while (results.Count > 1)
        {
            var next = new List<string>((results.Count + 1) / 2);
            for (int i = 0; i + 1 < results.Count; i += 2)
            {
                string sum = results.Count == 2 && narrowTo == 0 ? name : Next();
                target.Node.Add(new NodeProto
                {
                    OpType = "Add", Domain = domain, Input = { results[i], results[i + 1] }, Output = { sum }
                });
                next.Add(sum);
            }
            if ((results.Count & 1) != 0) next.Add(results[^1]);
            results = next;
        }
        if (narrowTo != 0) Cast(target, domain, results[0], name, narrowTo);
    }

    private static string Cast(GraphProto graph, string domain, string input, string output, int type)
    {
        graph.Node.Add(PortableKernels.Cast(domain, input, output, type));
        return output;
    }

    private IEnumerable<TensorEdge> Unchanged(Projection projection)
    {
        var used = new HashSet<int>();
        for (int slot = 0; slot < projection.Node.Input.Count; slot++)
        {
            if (projection.Node.Input[slot].Length == 0 ||
                projection.Parts.Any(part => part.Slot == slot && part.Tensor != null)) continue;
            var edge = graph[projection.Node.Input[slot]];
            if (used.Add(edge.Id)) yield return edge;
        }
    }

    // Probe only this operation and its weight preparation, never the full model
    // or a weight stream. StageWindow is the same admission rule as on the worker.
    private int Eligible(Projection projection, int width)
    {
        token.ThrowIfCancellationRequested();
        var model = graph.CreateHeader();
        var target = model.Graph = graph.CreateGraph(0);
        var inputs = new Dictionary<string, TensorLayout>(StringComparer.Ordinal);
        foreach (var feed in Unchanged(projection))
        {
            if (feed.Dense != null) target.Initializer.Add(feed.Dense);
            else if (feed.Sparse != null) target.SparseInitializer.Add(feed.Sparse);
            else
            {
                target.Input.Add(feed.Declaration);
                inputs.Add(feed.Name, feed.Layout);
            }
        }
        var weights = OnnxWeights.ForRewrite(graph);
        string result = Emit(projection, 0, width, target, weights);
        var layout = graph[projection.Node.Output[0]].Layout;
        if (projection.NarrowTo != 0) layout = layout with { ElementType = 1 };
        target.Output.Add(layout.AsBoundary(result));
        var probe = new OnnxGraph(model, inputs, weights, token, target: graph.Target);
        var window = new StageWindow(probe, budget.Limits);
        window.Measure(0, probe.Nodes.Length);
        return budget.Eligible(window);
    }
}
