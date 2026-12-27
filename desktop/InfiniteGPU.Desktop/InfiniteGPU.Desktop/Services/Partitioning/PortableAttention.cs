using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;
using Dimension = Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Desktop.Services.Partitioning;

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

        var expr = new OnnxExpression(node.Domain, names, nodes);
        string Scalar(float x)
        {
            string fp = expr.Constant(new TensorProto { DataType = 1, FloatData = { x } });
            return type == 1 ? fp : expr.Cast(fp, type);
        }
        string zero = Scalar(0), blocked = Scalar(float.NegativeInfinity);
        string queries = expr.Extent(q, -2), keys = expr.Extent(k, -2);
        string? history = Has(4) ? expr.Extent(node.Input[4], -2) : null;
        if (history != null) keys = expr.Call("Add", [history, keys]);
        string last = expr.Vector(-1);

        // Form the additive bias in [B or 1, H or 1, Q, K]. Use symbolic extents
        // from the actual tensors, so no sample-specific batch size is frozen.
        string? bias = mask;
        if (mask != null)
        {
            if (kind == 9) bias = expr.Call("Where", [mask, zero, blocked]);
            // Since Attention-24, even a singleton last dimension denotes a prefix.
            // Earlier schemas broadcast the singleton to every key via Expand below.
            if (padShortMasks && resize)
            {
                string padding = expr.Call("Sub", [keys, expr.Extent(mask, -1)]);
                string pads = expr.Concat(expr.Vector(0), expr.Call("Max", [padding, expr.Vector(0)]));
                bias = expr.Call("Pad", [bias!, pads, blocked, last]);
            }
        }

        if (lengths || causal)
        {
            string first = expr.Long(0);
            string one = expr.Long(1);
            string Positions(string count) => expr.Call("Range", [first, expr.Call("Squeeze", [count]), one]);
            string columns = Positions(keys);
            string? lens = null;
            if (lengths)
            {
                string shape = expr.Concat(expr.Extent(q, 0), expr.Vector(1, 1, 1));
                lens = expr.Call("Reshape", [node.Input[6], shape]);
            }
            string visible;
            if (causal)
            {
                string rows = expr.Call("Unsqueeze", [Positions(queries), last]);
                // Bottom-right alignment for an external cache, including negative
                // offsets. Earlier queries can have no valid key at all.
                string? offset = lens == null ? history : expr.Call("Sub", [lens, queries]);
                if (offset != null) rows = expr.Call("Add", [rows, offset]);
                visible = expr.Call("LessOrEqual", [columns, rows]);
            }
            else visible = expr.Call("Less", [columns, lens!]);
            bias = expr.Call("Where", [visible, bias ?? zero, blocked]);
        }

        string extent = expr.Concat(expr.Vector(1, 1), queries, keys);
        string complete = expr.Call("Expand", [bias!, extent]);
        string maximum = expr.Call("ReduceMax", [complete, last]);
        string empty = expr.Call("Equal", [maximum, blocked]);
        string safe = expr.Call("Where", [empty, zero, complete]);
        var fused = node.Clone();
        fused.Input.Clear();
        fused.Input.Add(new[] { q, k, v, safe });
        if (Has(4) || Has(5)) fused.Input.Add(node.Input.Skip(4).Take(2));
        if (causalFlag != null) fused.Attribute.RemoveAt(node.Attribute.IndexOf(causalFlag));
        fused.Output[0] = names.NewNode("attention");
        if (scores && mode != 0) fused.Output[3] = names.NewNode("scores");
        nodes.Add(fused);
        if (scores && mode != 0)
        {
            float cap = node.Attribute.FirstOrDefault(a => a.Name == "softcap")?.F ?? 0;
            string fill = mode == 3 ? zero : mode == 2 && cap > 0 ? Scalar(-cap) : blocked;
            expr.Assign(node.Output[3], "Where", [empty, fill, fused.Output[3]]);
        }

        if (rank == 4) expr.Assign(node.Output[0], "Where", [empty, zero, fused.Output[0]]);
        else
        {
            var perm = new AttributeProto
                { Name = "perm", Type = AttributeProto.Types.AttributeType.Ints, Ints = { 0, 2, 1, 3 } };
            string flags = expr.Call("Transpose", [empty], perm);
            string grouped = expr.Call("Reshape", [fused.Output[0], expr.Vector(0, 0, heads, -1)]);
            string filtered = expr.Call("Where", [flags, zero, grouped]);
            expr.Assign(node.Output[0], "Reshape", [filtered, expr.Vector(0, 0, -1)]);
        }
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
