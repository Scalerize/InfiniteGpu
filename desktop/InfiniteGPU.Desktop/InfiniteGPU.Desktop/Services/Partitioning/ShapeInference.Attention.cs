using System;
using System.Collections.Generic;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class ShapeInference
{
    internal static IEnumerable<(OperatorKey, ShapeBinding)> BoundedKernels()
    {
        var attention = new ShapeBinding(AttentionOutput, AttentionCost);
        yield return (new("", "Attention", 23), attention);
        foreach (string op in new[] { "Attention", "QAttention", "MultiHeadAttention", "GroupQueryAttention" })
            yield return (new("com.microsoft", op, 1), attention);
        yield return (new("com.microsoft", "MatMulNBits", 1), new(PackedProjection, PackedCost));
    }

    /// <summary>Normalized [batch, heads, length, width] view for masks, caches,
    /// output declarations, scratch memory and partitioning. No state tensors are read.</summary>
    internal readonly record struct AttentionGeometry(long Batch, long Heads, long KeyHeads, long Queries,
        long Keys, long Total, long KeyWidth, long ValueWidth, int Type, int ValueType,
        bool ExplicitHeads = false, bool CombinedState = false, long? Capacity = null, bool Variable = false)
    {
        internal long[] Scores => [Batch, Heads, Queries, Total];
    }

    private static long HeadWidth(long size, long heads) =>
        heads > 0 && size > 0 && size % heads == 0 ? size / heads : throw Invalid();

    internal static AttentionGeometry DescribeAttention(ShapeCall call)
    {
        var geometry = call.Key.Domain == "" ? StandardAttention(call) : call.Key.Name switch
        {
            "MultiHeadAttention" => MultiHead(call),
            "GroupQueryAttention" => GroupedHeads(call),
            "Attention" or "QAttention" => ProjectedAttention(call),
            _ => throw Unknown(call.Node)
        };
        if (geometry.Batch < 0 || geometry.Heads <= 0 || geometry.KeyHeads <= 0 ||
            geometry.Heads % geometry.KeyHeads != 0 || geometry.Queries < 0 || geometry.Keys < 0 ||
            geometry.Total < 0 || geometry.KeyWidth <= 0 || geometry.ValueWidth <= 0 ||
            geometry.Type is not (1 or 10 or 11 or 16) || geometry.ValueType is not (1 or 10 or 11 or 16))
            throw Invalid();
        return geometry;
    }

    private static AttentionGeometry StandardAttention(ShapeCall call)
    {
        var q = call.Input(0);
        var k = call.Input(1);
        var v = call.Input(2);
        var a = q.Dimensions;
        var b = k.Dimensions;
        var c = v.Dimensions;
        if (a.Length is not (3 or 4) || b.Length != a.Length || c.Length != a.Length ||
            q.ElementType != k.ElementType || a[0] != b[0] || a[0] != c[0] || b[^2] != c[^2]) throw Invalid();
        bool explicitHeads = a.Length == 4;
        long heads = Int(call.Node, "q_num_heads", explicitHeads ? a[1] : 0);
        long shared = Int(call.Node, "kv_num_heads", explicitHeads ? b[1] : 0);
        if (explicitHeads && (heads != a[1] || shared != b[1] || shared != c[1])) throw Invalid();
        long width = explicitHeads ? a[^1] : HeadWidth(a[^1], heads);
        if (width != (explicitHeads ? b[^1] : HeadWidth(b[^1], shared))) throw Invalid();
        long values = explicitHeads ? c[^1] : HeadWidth(c[^1], shared);
        var layout = new AttentionGeometry(a[0], heads, shared, a[^2], b[^2], b[^2], width, values,
            q.ElementType, v.ElementType, explicitHeads);
        long past = Past(call, 4, layout);
        layout = layout with { Total = checked(past + layout.Keys) };
        if (call.Has(6))
        {
            if (call.Has(4) || call.Input(6).Dimensions is not [var rows] || rows != layout.Batch ||
                call.Input(6).ElementType != 7 || HasOutput(call, 1) || HasOutput(call, 2)) throw Invalid();
        }
        if (call.Has(3))
        {
            var mask = call.Input(3);
            if (mask.ElementType != 9 && mask.ElementType != layout.Type) throw Invalid();
            Mask(mask.Dimensions, layout, call.Key.Version >= 24);
        }
        return layout;
    }

    private static AttentionGeometry MultiHead(ShapeCall call)
    {
        var q = call.Input(0);
        var a = q.Dimensions;
        long heads = Int(call.Node, "num_heads", 0);
        long keys, width, values;
        if (a.Length == 5)
        {
            if (call.Has(1) || call.Has(2) || a[2] != heads || a[3] != 3) throw Invalid();
            keys = a[1];
            width = values = a[4];
        }
        else
        {
            if (a.Length != 3) throw Invalid();
            width = HeadWidth(a[2], heads);
            var b = call.Input(1);
            if (b.ElementType != q.ElementType || b.Dimensions.Length < 3 || a[0] != b.Dimensions[0]) throw Invalid();
            var k = b.Dimensions;
            if (k.Length == 5)
            {
                if (k[2] != heads || k[3] != 2 || k[4] != width || call.Has(2)) throw Invalid();
                keys = k[1];
                values = width;
            }
            else
            {
                var value = call.Input(2);
                var v = value.Dimensions;
                if (value.ElementType != q.ElementType || k.Length is not (3 or 4) || k.Length != v.Length ||
                    k[0] != v[0] || k[^2] != v[^2] || k[^1] != (k.Length == 4 ? width : a[2]) ||
                    k.Length == 4 && (k[1] != heads || v[1] != heads)) throw Invalid();
                keys = k[^2];
                values = k.Length == 4 ? v[3] : HeadWidth(v[2], heads);
            }
        }
        var layout = new AttentionGeometry(a[0], heads, heads, a[1], keys, keys, width, values, q.ElementType, q.ElementType);
        long past = Past(call, 6, layout);
        if (call.Has(8))
        {
            if (!call.Has(6)) throw Invalid();
            layout = SharedCache(layout, past, call.Input(8));
        }
        else layout = layout with { Total = checked(keys + past) };
        if (call.Has(3) && (call.Input(3).Dimensions is not [var length] ||
            length != checked(heads * (2 * width + values)))) throw Invalid();
        if (call.Has(5)) Mask(call.Input(5).Dimensions, layout, false);
        return layout;
    }

    private static bool HasOutput(ShapeCall call, int index) =>
        call.Node.Output.Count > index && call.Node.Output[index].Length != 0;

    private static long Past(ShapeCall call, int index, AttentionGeometry g)
    {
        if (call.Has(index) != call.Has(index + 1)) throw Invalid();
        if (!call.Has(index)) return 0;
        var key = call.Input(index);
        var value = call.Input(index + 1);
        if (key.ElementType != g.Type || value.ElementType != g.ValueType ||
            key.Dimensions is not [var rows, var heads, var length, var width] ||
            rows != g.Batch || heads != g.KeyHeads || width != g.KeyWidth ||
            !value.Dimensions.AsSpan().SequenceEqual([rows, heads, length, g.ValueWidth])) throw Invalid();
        return length;
    }

    private static void Mask(long[] mask, AttentionGeometry g, bool requireFullKeys)
    {
        var scores = g.Scores;
        if (requireFullKeys && mask.Length > 0 && mask[^1] < scores[^1])
            throw new NotSupportedException("Declare the attention mask width so it can be padded to the full key sequence.");
        if (!Broadcast(scores, mask).AsSpan().SequenceEqual(scores)) throw Invalid();
    }

    private static AttentionGeometry SharedCache(AttentionGeometry g, long capacity, TensorLayout position)
    {
        if (position.ElementType != 6 || TensorLayout.Elements(position.Dimensions) != 1 || capacity < g.Keys)
            throw Invalid();
        if (position.Integers is not [var offset])
            return g with { Total = capacity, Capacity = capacity, Variable = true };
        if (offset < 0 || offset > capacity - g.Keys) throw Invalid();
        return g with { Total = offset + g.Keys, Capacity = capacity };
    }

    private static AttentionGeometry GroupedHeads(ShapeCall call)
    {
        var q = call.Input(0);
        if (q.Dimensions is not [var rows, var queries, var hidden] || call.Has(1) != call.Has(2))
            throw Invalid();
        long heads = Int(call.Node, "num_heads", 0), shared = Int(call.Node, "kv_num_heads", 0);
        long width = HeadWidth(hidden, call.Has(1) ? heads : checked(heads + 2 * shared));
        long keys = queries;
        if (call.Has(1))
        {
            var k = call.Input(1);
            var v = call.Input(2);
            if (k.ElementType != q.ElementType || v.ElementType != q.ElementType ||
                k.Dimensions is not [var count, var length, var features] || count != rows ||
                features != checked(shared * width) || !v.Dimensions.AsSpan().SequenceEqual(k.Dimensions))
                throw Invalid();
            keys = length;
        }
        var g = new AttentionGeometry(rows, heads, shared, queries, keys, keys, width, width, q.ElementType, q.ElementType);
        long past = Past(call, 3, g);
        if (call.Input(5) is not { ElementType: 6, Dimensions: [var batch] } || rows != batch ||
            call.Input(6) is not { ElementType: 6 } total || TensorLayout.Elements(total.Dimensions) != 1)
            throw Invalid();
        long upper = checked(past + keys);
        if (total.Integers is not [var lengthNow])
            return g with { Total = upper, Variable = true };
        if (lengthNow <= 0 || lengthNow > upper) throw Invalid();
        return g with { Total = lengthNow, Capacity = Math.Max(past, lengthNow) };
    }

    private static AttentionGeometry ProjectedAttention(ShapeCall call)
    {
        bool quantized = call.Key.Name == "QAttention";
        var x = call.Input(0);
        if (x.Dimensions is not [var rows, var length, var input] ||
            call.Input(1).Dimensions is not [var from, var output] || input != from) throw Invalid();
        var sizes = Vector(call.Node, "qkv_hidden_sizes");
        long heads = Int(call.Node, "num_heads", 0);
        if (sizes is not null && (sizes.Length != 3 || sizes[0] != sizes[1] ||
                checked(sizes[0] + sizes[1] + sizes[2]) != output) ||
            sizes == null && output % 3 != 0 ||
            call.Has(2) && (call.Input(2).Dimensions is not [var bias] || bias != output)) throw Invalid();
        long key = HeadWidth(sizes?[0] ?? output / 3, heads);
        long value = HeadWidth(sizes?[2] ?? output / 3, heads);
        int type = quantized ? call.Input(2).ElementType : x.ElementType;
        var layout = new AttentionGeometry(rows, heads, heads, length, length, length, key, value,
            type, type, CombinedState: true);
        int cache = quantized ? 8 : 4;
        bool shared = Flag(call, "past_present_share_buffer", false);
        if (shared && !call.Has(cache) || key != value && (call.Has(cache) || HasOutput(call, 1))) throw Invalid();
        if (call.Has(cache))
        {
            var memory = call.Input(cache);
            if (memory.ElementType != type ||
                memory.Dimensions is not [2, var batch, var count, var past, var size] ||
                rows != batch || count != heads || size != key) throw Invalid();
            layout = shared ? SharedCache(layout, past, call.Input(6)) : layout with { Total = checked(past + length) };
        }
        if (!quantized && call.Has(5)) Mask(call.Input(5).Dimensions, layout, false);
        return layout;
    }

    private static TensorLayout AttentionOutput(in ShapeCall call, int index, TensorLayout? declaration)
    {
        var g = DescribeAttention(call);
        long cache = g.Capacity ?? g.Total;
        if (index == 0) return new(g.Type, g.ExplicitHeads
            ? [g.Batch, g.Heads, g.Queries, g.ValueWidth]
            : [g.Batch, g.Queries, checked(g.Heads * g.ValueWidth)]);
        if (g.CombinedState) return index == 1
            ? new(g.Type, [2, g.Batch, g.Heads, cache, g.KeyWidth]) : throw Invalid();

        if (g.Variable && (index == 3 || g.Capacity == null))
        {
            // A runtime counter may distinguish an append-only cache from a reserved buffer.
            // Carry an exact fixed annotation only when it stays within the computed bound.
            if (declaration?.Dimensions is not [_, _, _, _] dims) throw Unknown(call.Node);
            long n = index == 3 ? dims[3] : dims[2];
            if (n <= 0 || n > cache) throw Invalid();
            if (index == 3) g = g with { Total = n };
            else cache = n;
        }
        return index switch
        {
            1 => new(g.Type, [g.Batch, g.KeyHeads, cache, g.KeyWidth]),
            2 => new(g.ValueType, [g.Batch, g.KeyHeads, cache, g.ValueWidth]),
            3 => new(call.Key.Name == "MultiHeadAttention" ? declaration?.ElementType ?? g.Type : g.Type, g.Scores),
            _ => throw Invalid()
        };
    }

    private static OperatorCost AttentionCost(ShapeCall call)
    {
        var g = DescribeAttention(call);
        checked
        {
            // Account for temporary softmax scores even when the kernel only exposes the final output.
            long scores = TensorLayout.Elements(g.Scores);
            long data = g.Batch * (g.KeyWidth + g.ValueWidth) *
                (g.Heads * g.Queries + g.KeyHeads * (g.Capacity ?? g.Total));
            long scalar = g.Type == 11 || g.ValueType == 11 ? 8 : 4;
            double work = 2d * scores * (g.KeyWidth + g.ValueWidth);
            if (g.CombinedState)
                work += 2d * g.Batch * g.Queries * call.Input(0).Dimensions[^1] * call.Input(1).Dimensions[^1];
            return new(scalar * (2 * scores + data), work);
        }
    }
}
