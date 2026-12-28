using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static SliceUpdate SliceUpdateCall(string name, bool backward, TensorSpec input, AtenArguments args)
    {
        var target = backward ? new TensorSpec(ScalarType.Float32, args.Axes("input_sizes")) : input;
        if (name == "as_strided_scatter") return StridedSlice(input, args);
        string selection = name is "select_scatter" or "select_backward" ? "select" : "slice";
        return new(SliceCall(selection, target, args), target.Dimensions.AsSpan(), backward);
    }

    // A dense base with one positively stepped axis is a normal SliceScatter.
    // Offsets into the caller's backing storage are not expressible on the FX wire.
    private static SliceUpdate StridedSlice(TensorSpec input, AtenArguments args)
    {
        var target = input.Dimensions.AsSpan();
        long[] sizes = args.Axes("size");
        long[] strides = args.Axes("stride");
        if (target.IsEmpty || target.Length != sizes.Length || sizes.Length != strides.Length ||
            args.Get("storage_offset") is not (null or AtenNone)) throw Unsupported();
        int selected = -1;
        long step = 1;
        long contiguous = 1;
        for (int axis = target.Length - 1; axis >= 0; --axis)
        {
            long stride = strides[axis];
            if (sizes[axis] < 1 || sizes[axis] > target[axis] || stride <= 0 ||
                stride > int.MaxValue || stride % contiguous != 0) throw Unsupported();
            if (sizes[axis] != target[axis] || stride != contiguous)
            {
                if (selected >= 0) throw Unsupported();
                selected = axis;
                step = stride / contiguous;
                if (sizes[axis] - 1 > (target[axis] - 1) / step) throw Invalid();
            }
            contiguous = checked(contiguous * target[axis]);
        }
        selected = Math.Max(0, selected);
        long stop = 1 + (sizes[selected] - 1) * step;
        return new(new SliceOperation(target.Length, [0], [stop], [selected], [step]), target, false);
    }

    private static SliceOperation SliceCall(string name, TensorSpec input, AtenArguments args)
    {
        var shape = input.Dimensions;
        int rank = shape.Length;
        if (name is "flip" or "fliplr" or "flipud")
        {
            long[] axes = name switch { "flip" => args.Axes("dims"), "fliplr" => [1], _ => [0] };
            if (axes.Length == 0) throw Unsupported();
            return new(rank, [.. Enumerable.Repeat(long.MaxValue, axes.Length)],
                [.. Enumerable.Repeat(long.MinValue, axes.Length)], axes, [.. Enumerable.Repeat(-1L, axes.Length)]);
        }

        long dim = args.Integer("dim");
        if (dim < 0) dim += rank;
        if ((ulong)dim >= (uint)rank) throw Invalid();
        if (name is "slice" or "slice_copy")
        {
            long step = args.Integer("step", 1);
            if (step <= 0) throw Unsupported();
            return new(rank, [args.Integer("start")], [args.Integer("end", long.MaxValue)], [dim], [step]);
        }

        bool select = name is "select" or "select_copy";
        long extent = shape[(int)dim];
        long start = args.Integer(select ? "index" : "start");
        if (start < 0) start += extent;
        long length = select ? 1 : args.Integer("length");
        if (start < 0 || start >= extent || length <= 0 || length > extent - start) throw Invalid();
        return new(rank, [start], [start + length], [dim], [1], removeAxis: select);
    }
}
