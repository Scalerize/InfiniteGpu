using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Training;

internal abstract partial class ReverseGraph
{
    // Match NumPy broadcasting in reverse. Reduce prepended dimensions and singleton axes.
    // Symbolic axes are checked at execution so a batch of one uses the same graph as a full batch.
    private string Unbroadcast(string gradient, string target, int rank)
    {
        int pad = rank - Rank(target);
        if (pad < 0) throw Invalid();
        if (rank == 0) return gradient;
        string axes;
        if (_fixed.TryGetValue(target, out var dimensions))
        {
            long[] fixedAxes = Enumerable.Range(0, rank).Where(i => i < pad || dimensions[i - pad] == 1)
                .Select(i => (long)i).ToArray();
            if (fixedAxes.Length == 0) return gradient;
            axes = Integers(fixedAxes);
        }
        else
        {
            string shape = Shape(target);
            if (pad > 0) shape = Emit("Concat", [Integers(Enumerable.Repeat(1L, pad).ToArray()), shape], Int("axis", 0));
            string singletons = Emit("Equal", shape, Integers(1));
            axes = Emit("Squeeze", Emit("NonZero", singletons), Integers(0));
        }

        string reduced = Emit("ReduceSum", [gradient, axes], Int("keepdims", 1), Int("noop_with_empty_axes", 1));
        return pad == 0 ? reduced : Reshape(reduced, Shape(target));
    }

    private string Reduction(NodeProto node, string dy)
    {
        string x = node.Input[0];
        if (Integer(node, "noop_with_empty_axes") != 0) throw Unsupported();
        if (Integer(node, "keepdims", 1) == 0)
        {
            string? axes = node.Input.Count > 1 && node.Input[1].Length > 0 ? node.Input[1] : null;
            if (node.Attribute.SingleOrDefault(a => a.Name == "axes") is { Ints.Count: > 0 } attr)
                axes = Integers(attr.Ints.ToArray());
            if (axes != null) dy = Emit("Unsqueeze", dy, axes);
        }
        if (node.OpType == "ReduceMean")
        {
            string elements = Float(Emit("Size", x));
            string outputs = Float(Emit("Size", node.Output[0]));
            dy = Emit("Mul", dy, Emit("Div", outputs, elements));
        }
        return Emit("Expand", dy, Shape(x));
    }
}
