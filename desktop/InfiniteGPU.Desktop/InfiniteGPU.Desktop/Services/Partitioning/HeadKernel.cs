using System;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Positional contract shared by training, the independent-sample proof and the head partitioner.
/// Other fused operators can have different state and mask semantics under the same name.</summary>
internal sealed record HeadKernel(ShapeInference.AttentionGeometry Layout, bool Microsoft,
    bool Packed, bool RepeatKeys, bool InitialCache, bool CompleteCache)
{
    internal int Mask => Microsoft ? 5 : 3;
    internal int Past => Microsoft ? 6 : 4;
    internal bool SharedKeys => Layout.KeyHeads == 1;
    internal int Groups => (int)(SharedKeys ? Layout.Heads : Layout.KeyHeads);
    internal bool NeedsLowering => Packed || RepeatKeys || InitialCache || CompleteCache;

    internal static HeadKernel? Describe(OnnxGraph graph, NodeProto node)
    {
        var key = graph.Key(node);
        bool microsoft = key is { Domain: "com.microsoft", Name: "MultiHeadAttention", Version: 1 };
        if (!microsoft && key is not { Domain: "", Name: "Attention", Version: 23 or 24 } ||
            graph.Schema(node) is not { Rule: PartitionRule.Attention, Effects: OperatorEffects.None } ||
            node.Output.Count is < 1 or > 4 || node.Output[0].Length == 0 ||
            node.Attribute.Any(a => a.Type is not (AttributeProto.Types.AttributeType.Int or AttributeProto.Types.AttributeType.Float)))
            return null;
        var inputs = new TensorLayout?[node.Input.Count];
        for (int i = 0; i < inputs.Length; ++i)
            if (node.Input[i].Length > 0) inputs[i] = graph[node.Input[i]].Layout;
        var call = new ShapeCall(key, node, inputs);
        // Buffer aliasing, a runtime cache position and beam indirection require a
        // different state protocol. Ordinary past/present pairs are immutable here.
        int last = microsoft ? 7 : key.Version == 23 ? 5 : 6;
        if (inputs.Skip(last + 1).Any(i => i.HasValue)) return null;
        var layout = ShapeInference.DescribeAttention(call);
        if (layout.Variable || layout.Capacity != null || layout.CombinedState ||
            layout.Heads > int.MaxValue || layout.KeyWidth > int.MaxValue || layout.ValueWidth > int.MaxValue ||
            layout.Queries == 0 || layout.Keys == 0 ||
            call.Input(0).Dimensions.Length == 3 && layout.Heads * Math.Max(layout.KeyWidth, layout.ValueWidth) > int.MaxValue)
            return null;

        bool packed = microsoft && (call.Input(0).Dimensions.Length == 5 ||
            call.Has(1) && call.Input(1).Dimensions.Length == 5);
        if (microsoft && (call.Has(3) && call.Input(3).Dimensions[0] > int.MaxValue ||
            call.Has(5) && call.Input(5).Dimensions.Length != 4)) return null;

        // ORT 1.23 checks this dimension against the key count, while ONNX defines
        // per-query masks. Expand only the affected key groups inside their rank.
        bool repeat = !microsoft && layout.KeyHeads != layout.Heads && call.Has(3) &&
            call.Input(3).Dimensions is { Length: >= 3 } mask && mask[^3] != 1;
        bool initial = !microsoft && layout.Total == layout.Keys &&
            (call.Has(4) || node.Output.Skip(1).Take(2).Any(name => name.Length > 0));
        bool complete = !microsoft && layout.Total > layout.Keys &&
            (node.Output.Count < 3 || node.Output[1].Length == 0 || node.Output[2].Length == 0);
        return new(layout, microsoft, packed, repeat, initial, complete);
    }
}
