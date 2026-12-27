using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    // Lower an exchange to the ordinary, versioned stage DAG. No new transport command
    // or unrestricted peer access is needed. Each consumer receives only its named
    // input slices and the authenticated transfer path retains its existing receipts.
    private sealed record Link(TensorCollective Plan, int SourceAxis, int TargetAxis, int TargetWidth,
        int[] SourceWidths, List<string>[] Inbox);

    private sealed record Connections(Dictionary<int, Link> Outgoing, Dictionary<int, Link> Incoming,
        Dictionary<int, Division> Divisions);

    private Connections Connect(Dictionary<int, Division> divisions)
    {
        var links = new Connections(new(), new(), new(divisions));
        foreach (var (index, cut) in divisions.OrderBy(pair => pair.Key))
        {
            token.ThrowIfCancellationRequested();
            // The producer and its sole consumer must both already need a division.
            // A residual or public result continues to use the ordinary assembly.
            if (links.Incoming.ContainsKey(index) || cut.Projection.Matrix == null ||
                cut.Projection.NarrowTo != 0 || !cut.Parallel || cut.Widths.Length > 4) continue;
            var edge = graph[cut.Projection.Node.Output[0]];
            if (edge.PublicOutput || edge.LastUse != edge.Producer + 1 || edge.LastUse >= graph.Nodes.Length ||
                edge.Layout.ElementType != 1 || edge.Bytes > Array.MaxLength ||
                graph.Key(cut.Projection.Node).Version < 10) continue;
            int next = graph.Nodes[edge.LastUse].SourceIndex;
            if (next <= index || !divisions.TryGetValue(next, out var consumer) || !consumer.Parallel ||
                consumer.Widths.Length > 4 || consumer.Projection.Matrix == null ||
                consumer.Projection.Node.Input[0] != edge.Name ||
                consumer.Projection.Node.Input.Count(name => name == edge.Name) != 1) continue;

            // A standalone dense product usually favors a complete dot product. If an
            // upstream shard already exists, first try consuming just the matching K
            // interval. Never turn a contiguous pinned read into a strided download.
            if (consumer.Projection.Matrix.Value.Axis != ProjectionAxis.Contracted)
            {
                var product = Candidates(consumer.Projection.Node)
                    .FirstOrDefault(p => p.Matrix is { Axis: ProjectionAxis.Contracted });
                if (product == null || StridedRead(product) ||
                    Allocate(product, consumer.Widths.Length) is not { } replacement ||
                    replacement.Widths.Length != consumer.Widths.Length) continue;
                consumer = replacement with { Parallel = true };
            }
            if (consumer.Projection.Matrix is not { Axis: ProjectionAxis.Contracted } matrix ||
                consumer.Projection.Parts.All(p => p is not { Slot: 0, Tensor: null, Scale: 1 })) continue;

            int axis = cut.Projection.OutputAxis;
            var shape = Array.ConvertAll(edge.Layout.Dimensions, static d => checked((int)d));
            TensorCollective plan;
            if (axis < 0)
            {
                if (cut.Widths.Length != consumer.Widths.Length) continue;
                plan = TensorCollective.Gather(shape, matrix.InputAxis, consumer.Widths).Adjoint();
            }
            else plan = TensorCollective.AllToAll(shape, axis, cut.Widths, matrix.InputAxis, consumer.Widths);
            // Count local blocks too: the scheduler is free to move a later stage to a
            // different PC. A new exchange must stay below the old gather + fan-out.
            long moved = plan.Movements.Sum(m => (long)m.Read.Elements * sizeof(float));
            long prior = checked(edge.Bytes * (consumer.Widths.Length + (axis < 0 ? cut.Widths.Length : 1)));
            if (moved >= prior) continue;
            var link = new Link(plan, axis, matrix.InputAxis, shape[matrix.InputAxis], cut.Widths,
                consumer.Widths.Select(_ => new List<string>()).ToArray());
            links.Outgoing.Add(index, link);
            links.Incoming.Add(next, link);
            links.Divisions[next] = consumer;
        }
        return links;
    }

    private string SendParts(GraphProto target, Link link, string domain, int sender, string tensor)
    {
        string last = tensor;
        foreach (var move in link.Plan.Movements)
        {
            if (move.Sender != sender) continue;
            var read = move.Read;
            int axisWidth = link.SourceAxis == link.TargetAxis ? link.SourceWidths[sender] : link.TargetWidth;
            int unit = read.Stride / axisWidth;
            last = read.Width == read.Stride ? tensor :
                Slice(target, domain, tensor, link.TargetAxis, read.Offset / unit, read.Width / unit);
            link.Inbox[move.Receiver].Add(last);
        }
        return last;
    }

    private string ReceiveParts(GraphProto target, Link link, string domain, int receiver)
    {
        var parts = link.Inbox[receiver];
        if (parts.Count == 1) return parts[0];
        if (parts.Count == 0) throw new InvalidDataException("A projection is missing an input fragment.");
        string name = Next();
        Assemble(target, parts, name, domain, link.SourceAxis);
        return name;
    }
}
