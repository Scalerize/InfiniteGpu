using System;
using System.Collections.Generic;
using System.Linq;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    private sealed record Correction(NodeProto Operation, int LocalSlot);
    private sealed record HeadColumns(Projection Projection, Correction[] Corrections, int Offset, int Size,
        long[] Order, Correction[] PerHead, NodeProto? Packed);

    private HeadColumns? RecognizeColumns(AttentionRegions regions, string input, int heads, bool key)
    {
        if (graph[input].Layout.Dimensions[1] != heads) return null;
        var perHead = new List<Correction>();
        while (perHead.Count < 4 && Pointwise(regions, input) is { } transform)
        {
            perHead.Add(transform);
            input = transform.Operation.Input[transform.LocalSlot];
        }
        long[] order = key ? [0, 2, 3, 1] : [0, 2, 1, 3];
        var layout = RecognizeLayout(regions, input, heads, order, key);
        if (layout == null) return null;
        perHead.Reverse();
        return ProjectedColumns(regions, layout, heads, order, perHead.ToArray());
    }

    private HeadColumns? ProjectedColumns(AttentionRegions regions, HeadLayout layout, int heads, long[] order,
        Correction[] perHead)
    {
        var source = layout.Source;

        // Bias and adapter corrections may be separate additions. Keep the original
        // ordering, including whether the matrix is the right or left operand.
        var corrections = new List<Correction>();
        while (source is { OpType: "Add", Input.Count: 2 } && corrections.Count < 4)
        {
            if (source.Input[0] == source.Input[1]) return null;
            int slot = regions.PrivateSource(source.Input[0])?.OpType is "MatMul" or "Add" ? 0 : 1;
            var biasShape = graph[source.Input[1 - slot]].Layout.Dimensions;
            var projected = graph[source.Input[slot]].Layout.Dimensions;
            if (projected.Length != 3 || biasShape.Length > 3 ||
                !projected.AsSpan().SequenceEqual(graph[source.Output[0]].Layout.Dimensions)) return null;
            corrections.Add(new(source, slot));
            source = regions.PrivateSource(source.Input[slot]);
        }
        if (source is not { OpType: "MatMul", Input.Count: 2 }) return null;
        var dims = graph[source.Input[0]].Layout.Dimensions;
        var weights = graph[source.Input[1]].Layout.Dimensions;
        if (dims.Length != 3 || weights.Length != 2 ||
            weights[1] != (layout.Packed == null ? 1L : 3L) * heads * layout.Size)
            return null;
        var columns = StaticColumns(source);
        if (columns == null) return null;
        corrections.Reverse();
        return new(columns, corrections.ToArray(), layout.Offset, layout.Size, order, perHead, layout.Packed);
    }

    // Exported scaled attention sometimes applies factors separately to Q and K.
    // Only peel dimension-preserving operations with no additional readers.
    private Correction? Pointwise(AttentionRegions regions, string input)
    {
        var operation = regions.PrivateSource(input);
        if (operation is not ({ OpType: "Cast" or "Identity", Input.Count: 1 } or
            { OpType: "Add" or "Sub" or "Mul" or "Div", Input.Count: 2 })) return null;
        if (operation.Input.Count == 2 && operation.Input[0] == operation.Input[1]) return null;
        var output = graph[input].Layout.Dimensions;
        for (int i = 0; i < operation.Input.Count; i++)
        {
            string value = operation.Input[i];
            if (graph[value].Layout.Dimensions.AsSpan().SequenceEqual(output) && regions.PrivateSource(value) != null)
                return new(operation, i);
        }
        return null;
    }

    private Projection? StaticColumns(NodeProto source) =>
        Candidates(source).FirstOrDefault(candidate =>
            candidate.OutputAxis == 2 && candidate.Parts is [{ Slot: 1, Tensor: not null }]);

    private static bool Permutation(NodeProto? node, params long[] axes) =>
        node is { OpType: "Transpose", Input.Count: 1 } &&
        node.Attribute.FirstOrDefault(attribute => attribute.Name == "perm")?.Ints.SequenceEqual(axes) == true;
}
