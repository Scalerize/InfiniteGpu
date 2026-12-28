using Onnx;

namespace InfiniteGPU.Formats.Onnx;

/// <summary>One visibility rule for imported graphs and typed regions. The mask and
/// cache lengths are ordinary graph operands, never sampled at compilation.</summary>
internal static class AttentionModel
{
    internal static void Expand(NodeProto node, IOnnxNames names, List<NodeProto> nodes,
        int type, int rank, int kind, bool padPrefix)
    {
        bool Has(int i) => node.Input.Count > i && node.Input[i].Length != 0;
        bool lengths = Has(6);
        var causalFlag = node.Attribute.FirstOrDefault(a => a.Name == "is_causal");
        bool causal = causalFlag?.I == 1;
        string? mask = Has(3) ? node.Input[3] : null;
        bool scores = node.Output.Count == 4 && node.Output[3].Length > 0;
        long mode = node.Attribute.FirstOrDefault(a => a.Name == "qk_matmul_output_mode")?.I ?? 0;
        long heads = node.Attribute.FirstOrDefault(a => a.Name == "q_num_heads")?.I ?? 0;
        string q = node.Input[0], k = node.Input[1], v = node.Input[2];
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
            if (padPrefix)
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
    }

    /// <summary>Align each key/value head with its contiguous group of query heads.
    /// Only needed when the provider indexes a per-query mask by key head.</summary>
    internal static string RepeatHeads(string input, int rank, long width, long queries, long keys,
        Func<string, string, long[], string> shape)
    {
        if (queries == keys) return input;
        long copies = queries / keys;
        var grouped = rank == 3 ? shape("Reshape", input, [0, 0, keys, 1, width]) :
            shape("Unsqueeze", input, [2]);
        var expanded = shape("Expand", grouped, rank == 3 ? [1, 1, 1, copies, 1] : [1, 1, copies, 1, 1]);
        return shape("Reshape", expanded, rank == 3 ? [0, 0, -1] : [0, queries, -1, width]);
    }
}
