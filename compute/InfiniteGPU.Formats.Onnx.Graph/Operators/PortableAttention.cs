using System;
using System.Collections.Generic;
using System.Linq;
using global::Onnx;
using Dimension = global::Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Normalize cache lengths and causal visibility before the fused attention call.
/// ORT 1.24 reads only inputs 0..5 and requires a full-width mask. Represent all
/// additional work as ordinary, priced nodes, including the empty-row guard.</summary>
internal static class PortableAttention
{
    internal static bool Expand(NodeProto node, KernelTypes types, GraphNames names, List<NodeProto> nodes,
        bool padShortMasks)
    {
        bool Has(int i) => node.Input.Count > i && node.Input[i].Length != 0;
        bool lengths = Has(6);
        var causalFlag = node.Attribute.FirstOrDefault(a => a.Name == "is_causal");
        if (causalFlag is { } flag && (flag.Type != AttributeProto.Types.AttributeType.Int ||
            !flag.HasI || flag.I is not (0 or 1))) throw OnnxFields.Malformed();
        bool causal = causalFlag?.I == 1;
        string? mask = Has(3) ? node.Input[3] : null;
        int kind = mask == null ? 0 : types.Resolve(mask);
        bool scores = node.Output.Count == 4 && node.Output[3].Length > 0;
        long mode = node.Attribute.FirstOrDefault(a => a.Name == "qk_matmul_output_mode")?.I ?? 0;
        bool convert = lengths || causal || padShortMasks && kind == 9;
        bool resize = mask != null && NeedsWidth(types, mask, node.Input[1], Has(4) ? node.Input[4] : null,
            padShortMasks, convert);
        if (!convert && !resize || !lengths && mask == null && (!scores || mode != 1))
            return false;
        if (lengths && (Has(4) || Has(5) || node.Output.Skip(1).Take(2).Any(x => x.Length != 0) ||
            types.Resolve(node.Input[6]) is not (0 or 7))) throw OnnxFields.Malformed();

        string q = node.Input[0], k = node.Input[1], v = node.Input[2];
        int type = types.Resolve(q);
        if (type is not (1 or 10) || types.Resolve(k) != type || types.Resolve(v) != type ||
            mask != null && kind != 9 && kind != type) return false;
        long heads = node.Attribute.FirstOrDefault(a => a.Name == "q_num_heads")?.I ?? 0;
        int rank = types.Shape(q)?.Dim.Count ?? (heads > 0 ? 3 : 4);
        if (rank is not (3 or 4) || rank == 3 && heads <= 0) throw OnnxFields.Malformed();

        AttentionModel.Expand(node, names, nodes, type, rank, kind, padShortMasks && resize);
        return true;
    }

    private static bool NeedsWidth(KernelTypes types, string mask, string key, string? past,
        bool padShortMasks, bool convert)
    {
        Dimension? Length(string name)
        {
            if (types.Shape(name)?.Dim is { Count: >= 2 } axes) return axes[^2];
            return types.FixedDimensions(name) is { Length: >= 2 } dims ? new Dimension { DimValue = dims[^2] } : null;
        }

        var shape = types.Shape(mask)?.Dim;
        if (shape is { Count: 0 }) return false;
        // A normalized additive mask is an unannotated intermediate, or an anonymous
        // boundary after a split. Head slices can be shared [H,Q,K] or per batch
        // [B,H,Q,K]. StandardAttention rechecks the physical width at admission.
        if (shape is { Count: 3 or 4 } && shape.All(d => d.ValueCase == Dimension.ValueOneofCase.None))
            return convert;
        Dimension width;
        if (shape != null) width = shape[^1];
        else if (types.FixedDimensions(mask) is { } fixedMask)
        {
            if (fixedMask.Length == 0) return false;
            width = new Dimension { DimValue = fixedMask[^1] };
        }
        else return convert || types.IsSource(mask);

        if (!padShortMasks && width.HasDimValue && width.DimValue != 1) return false;
        if (Length(key) is not { } keys) return true;
        if (past == null) return !KernelTypes.SameExtent(width, keys);
        return !width.HasDimValue || !keys.HasDimValue || Length(past) is not { HasDimValue: true } history ||
            width.DimValue != checked(history.DimValue + keys.DimValue);
    }
}
