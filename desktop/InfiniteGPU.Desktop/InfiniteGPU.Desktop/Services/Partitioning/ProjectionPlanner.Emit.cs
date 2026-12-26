using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Google.Protobuf;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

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

    private string Emit(Projection projection, int first, int count, GraphProto target, OnnxWeights weights)
    {
        var op = Copy(projection.Node, Next());
        // Gemm already applies alpha to each product. Apply beta*C exactly once.
        if (projection.OutputAxis < 0 && first != 0 && op.OpType == "Gemm" && op.Input.Count == 3)
            op.Input.RemoveAt(2);
        if (op.OpType == "Conv")
            for (int i = 0; i < op.Attribute.Count; i++)
                if (op.Attribute[i] is { Name: "group", I: > 1 })
                    op.Attribute[i] = new AttributeProto { Type = AttributeProto.Types.AttributeType.Int, Name = "group", I = count };
        foreach (var part in projection.Parts)
        {
            int offset = checked(first * part.Scale);
            int width = checked(count * part.Scale);
            string value = Next();
            if (part.Tensor != null)
            {
                target.Initializer.Add(weights.Band(graph.Weights, part.Tensor, value, part.Axis, offset, width));
                for (int i = part.Preparation.Count - 1; i >= 0; i--)
                {
                    var step = Copy(part.Preparation[i], Next());
                    step.Input[0] = value;
                    value = step.Output[0];
                    target.Node.Add(step);
                }
            }
            else
            {
                target.Node.Add(new NodeProto
                {
                    OpType = "Slice", Domain = op.Domain,
                    Input = { op.Input[part.Slot], Scalar(offset), Scalar(offset + width), Scalar(part.Axis) },
                    Output = { value }
                });
            }
            op.Input[part.Slot] = value;
        }
        if (op.OpType == "Gather" && projection.OutputAxis < 0)
            return LookupRows(op, first, count, projection.Width, graph[projection.Node.Output[0]].Layout.ElementType, target);
        if (projection.NarrowTo != 0)
            for (int i = 0; i < op.Input.Count; i++)
                if (op.Input[i].Length != 0) op.Input[i] = Cast(target, op.Domain, op.Input[i], Next(), 1);
        target.Node.Add(op);
        return op.Output[0];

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

    private void Assemble(Projection projection, List<string> results, GraphProto target)
    {
        string name = projection.Node.Output[0];
        string domain = projection.Node.Domain;
        if (projection.OutputAxis >= 0)
        {
            target.Node.Add(new NodeProto
            {
                OpType = "Concat", Domain = domain, Input = { results }, Output = { name },
                Attribute = { new AttributeProto { Name = "axis", Type = AttributeProto.Types.AttributeType.Int, I = projection.OutputAxis } }
            });
            return;
        }
        // Keep the reduction deterministic, with bounded fan-in and logarithmic depth.
        while (results.Count > 1)
        {
            var next = new List<string>((results.Count + 1) / 2);
            for (int i = 0; i + 1 < results.Count; i += 2)
            {
                string sum = results.Count == 2 && projection.NarrowTo == 0 ? name : Next();
                target.Node.Add(new NodeProto
                {
                    OpType = "Add", Domain = domain, Input = { results[i], results[i + 1] }, Output = { sum }
                });
                next.Add(sum);
            }
            if ((results.Count & 1) != 0) next.Add(results[^1]);
            results = next;
        }
        if (projection.NarrowTo != 0) Cast(target, domain, results[0], name, projection.NarrowTo);
    }

    private static string Cast(GraphProto graph, string domain, string input, string output, int type)
    {
        graph.Node.Add(new NodeProto
        {
            Domain = domain, OpType = "Cast", Input = { input }, Output = { output },
            Attribute = { new AttributeProto { Name = "to", Type = AttributeProto.Types.AttributeType.Int, I = type } }
        });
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
        var probe = new OnnxGraph(model, inputs, weights, token);
        var window = new StageWindow(probe);
        window.Measure(0, probe.Nodes.Length);
        return budget.Eligible(window);
    }
}
