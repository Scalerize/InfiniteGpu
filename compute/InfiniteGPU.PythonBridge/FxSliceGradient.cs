using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

/// <summary>Derivatives of dense, non-aliasing slices. A selection writes its
/// cotangent into zeros. A replacement masks the corresponding cotangent of
/// the base, and the replaced rows form the independent updates gradient.</summary>
internal static class FxSliceGradient
{
    internal static bool Supports(FxAtenCall? call) =>
        call is { Map: null, Parts: > 0, Slots.Length: 1 } && AtenOperations.IsPartition(call.Resolve()) ||
        call is { Map: null, Output: 0 } && (call.Name, call.Overload, call.Slots.Length) is
            ("select_copy", "int", 1) or ("slice_copy", "Tensor", 1) or ("narrow_copy", "", 1) or
            ("select_scatter" or "slice_scatter", "", 2);

    internal static long Cost(PortableOperation operation, TensorSpec input, TensorSpec selected)
    {
        if (operation is SliceOperation slice)
        {
            var reverse = new SliceUpdate(slice, input.Dimensions.AsSpan(), true);
            return new SliceUpdateLayout(reverse, [selected]).Workspace + input.Bytes + selected.Bytes;
        }
        var update = (SliceUpdate)operation;
        // g, masked g, selected rows, zeros, and the optional squeezed intermediate.
        return new SliceUpdateLayout(update, [input, selected]).Workspace + 2L * input.Bytes +
            (update.Selection.RemoveAxis ? 3L : 2L) * selected.Bytes +
            (4 + selected.Dimensions.Length) * sizeof(long) + sizeof(float);
    }

    internal static void Emit(FxAtenCall call, int[] shape, int g, Func<FxStep, int> append,
        Action<int, int, int> accumulate)
    {
        if (call.Parts > 0)
        {
            var input = new TensorSpec(ScalarType.Float32, Array.ConvertAll(shape, static d => (long)d));
            var selected = (SliceOperation)AtenOperations.BindCall(call.Resolve(), [input], call.Arguments,
                internalView: true, output: call.Output, listLength: call.Parts).Operation;
            var axis = new AtenInteger("dim", selected.Axes[0]);
            call = selected.RemoveAxis
                ? new("select_copy", "int", call.Slots, new(axis, new AtenInteger("index", selected.Starts[0])))
                : new("slice_copy", "Tensor", call.Slots, new(axis, new AtenInteger("start", selected.Starts[0]),
                    new AtenInteger("end", selected.Ends[0])));
        }
        int x = call.Slots[0];
        bool single = call.Name is "select_copy" or "select_scatter";
        if (call.Slots.Length == 2)
        {
            var pick = new FxAtenCall(single ? "select_copy" : "slice_copy", single ? "int" : "Tensor",
                [g], call.Arguments);
            int selected = append(new(FxOp.Aten, g, Call: pick));
            int zero = append(new(FxOp.Aten, selected, Call: new("zeros_like", "", [selected], new())));
            int masked = append(new(FxOp.Aten, g, Call: call with { Slots = [g, zero] }));
            accumulate(x, masked, x);
            accumulate(call.Slots[1], selected, call.Slots[1]);
            return;
        }

        long Integer(string name, long fallback = 0) =>
            call.Arguments.Values.OfType<AtenInteger>().SingleOrDefault(a => a.Name == name)?.Value ?? fallback;
        long dim = Integer("dim");
        long index = dim < 0 ? dim + shape.Length : dim;
        if ((ulong)index >= (uint)shape.Length) throw new InvalidDataException("Invalid slice axis.");
        long extent = shape[index];
        var args = new List<AtenArgument> { new AtenIntegers("input_sizes", [.. shape.Select(i => (long)i)]),
            new AtenInteger("dim", dim) };
        if (single)
            args.Add(new AtenInteger("index", Integer("index")));
        else
        {
            long start = Integer("start"), end = Integer("end", extent);
            if (call.Name == "narrow_copy")
            {
                if (start < 0) start += extent;
                end = checked(start + Integer("length"));
            }
            args.Add(new AtenInteger("start", start));
            args.Add(new AtenInteger("end", end));
            args.Add(new AtenInteger("step", Integer("step", 1)));
        }
        var adjoint = new FxAtenCall(single ? "select_backward" : "slice_backward", "", [g], new([.. args]));
        accumulate(x, append(new(FxOp.Aten, g, Call: adjoint)), x);
    }
}
