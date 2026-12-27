using System;
using System.Linq;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    private sealed record HeadLayout(NodeProto Source, int Offset, int Size, NodeProto? Packed);

    // One projection grouped into [B,T,H,D], or consecutive Q/K/V blocks split
    // either before grouping or by indexing the third axis of [B,T,3,H,D].
    private HeadLayout? RecognizeLayout(AttentionRegions regions, string input, int heads, long[] order, bool key)
    {
        var next = regions.PrivateSource(input);
        if (key && Permutation(next, 0, 1, 3, 2))
        {
            order = [0, 2, 1, 3];
            next = regions.PrivateSource(next!.Input[0]);
        }
        if (Permutation(next, order))
        {
            order = [0, 1, 2, 3];
            next = regions.PrivateSource(next!.Input[0]);
        }

        int block = 0;
        NodeProto? packed = null;
        if (next is { OpType: "Gather", Input.Count: 2 })
        {
            var index = graph[next.Input[1]];
            if (index.Layout is not { Dimensions.Length: 0, ElementType: 6 or 7, Integers: [long value] } ||
                value is < -3 or >= 3 || regions.StoredValue(index) == null) return null;
            packed = regions.PrivateSource(next.Input[0], readers: 3);
            if (packed == null || !UnpackOrder(next, packed, order)) return null;
            block = (int)(value < 0 ? value + 3 : value);
            next = packed.OpType == "Transpose" ? regions.PrivateSource(packed.Input[0]) : packed;
        }
        else if (!order.AsSpan().SequenceEqual([0L, 1, 2, 3])) return null;

        if (next is not { OpType: "Reshape", Input.Count: 2 } ||
            (next.Attribute.FirstOrDefault(a => a.Name == "allowzero")?.I ?? 0) is not (0 or 1) ||
            graph[next.Input[1]].Layout.Integers == null) return null;
        var grouped = graph[next.Output[0]].Layout.Dimensions;
        var flat = graph[next.Input[0]].Layout.Dimensions;
        // An exporter can use allowzero=1 with explicit symbolic B and T. Positive
        // lengths make the equivalent local [0,0,H,D] reshape safe for every valid batch.
        int blocks = packed == null ? 1 : 3;
        if (grouped.Length != (blocks == 1 ? 4 : 5) || grouped.Any(d => d < 1) ||
            blocks == 3 && grouped[2] != 3 || grouped[^2] != heads || flat.Length != 3 ||
            flat[0] != grouped[0] || flat[1] != grouped[1] ||
            flat[2] > int.MaxValue || flat[2] != (long)blocks * heads * grouped[^1]) return null;

        var source = regions.PrivateSource(next.Input[0]);
        if (packed == null && source is { OpType: "Split", Output.Count: 3 })
        {
            if (flat[2] > int.MaxValue / 3 ||
                (source.Attribute.FirstOrDefault(a => a.Name == "axis")?.I ?? 0) is not (-1 or 2) ||
                source.Output.Any(n => n.Length == 0 || !graph[n].Layout.Dimensions.AsSpan().SequenceEqual(flat)))
                return null;
            block = source.Output.IndexOf(next.Input[0]);
            packed = source;
            source = regions.PrivateSource(source.Input[0]);
        }
        return source == null ? null : new(source, checked(block * heads * (int)grouped[^1]), (int)grouped[^1], packed);
    }

    // Removing a selector is valid only if it indexes the QKV dimension and the
    // remaining permutation is exactly the order expected by this attention operand.
    private static bool UnpackOrder(NodeProto gather, NodeProto packed, long[] order)
    {
        long axis = gather.Attribute.FirstOrDefault(a => a.Name == "axis")?.I ?? 0;
        if (axis < 0) axis += 5;
        if (axis is < 0 or >= 5) return false;
        long[]? axes = packed.OpType == "Transpose" && packed.Input.Count == 1
            ? packed.Attribute.FirstOrDefault(a => a.Name == "perm")?.Ints.ToArray() : [0, 1, 2, 3, 4];
        return axes is { Length: 5 } && axes[axis] == 2 &&
            axes.Where((_, i) => i != axis).Select(p => p > 2 ? p - 1 : p).SequenceEqual(order);
    }
}
