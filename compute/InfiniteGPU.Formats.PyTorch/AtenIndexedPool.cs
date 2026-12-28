using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static MaxUnpooling UnpoolCall(string name, AtenArguments args)
    {
        int rank = name == "max_unpool2d" ? 2 : 3;
        var shape = args.Axes("output_size");
        if (shape.Length != rank) throw Invalid();
        if (rank == 3)
        {
            var strides = args.Axes("stride");
            var pads = args.Axes("padding");
            if (strides.Length != 3 || strides.Any(x => x is < 1 or > int.MaxValue) ||
                pads.Length != 3 || pads.Any(x => x is < 0 or > int.MaxValue))
                throw Invalid();
        }
        return new(shape);
    }

    private static FractionalPooling FractionalPoolCall(string name, AtenArguments args, bool indices)
    {
        var op = new FractionalPooling(args.Axes("kernel_size"), args.Axes("output_size"), indices);
        if (op.SpatialRank != name[^2] - '0') throw Invalid();
        return op;
    }

    private static IndexedPoolAdjoint IndexedPoolReverse(string name, IReadOnlyList<TensorSpec> inputs, AtenArguments args)
    {
        if (name == "max_pool2d_backward")
        {
            if (inputs.Count != 2) throw Invalid();
            return new(IndexedPoolCall("max_pool2d_with_indices", inputs[1], args, true));
        }
        if (inputs.Count != 3) throw Invalid();
        name = name[..^"_backward".Length];
        if (name.StartsWith("fractional_", StringComparison.Ordinal))
        {
            var fractions = FractionalPoolCall(name, args, true);
            FractionalPoolLayout.CheckSource(fractions, inputs[1]);
            // Both algorithms scatter the upstream gradient into the recorded
            // per-plane positions. The backward pass must never resample.
            return new(new IndexedPooling(fractions.OutputSize.AsSpan(), true));
        }
        if (!name.StartsWith("adaptive_", StringComparison.Ordinal))
            return new(IndexedPoolCall(name, inputs[1], args, true));

        int rank = name[^2] - '0';
        var output = inputs[0].Dimensions;
        if (output.Length - rank is not (1 or 2)) throw Invalid();
        return new(new IndexedPooling(output.AsSpan()[^rank..], true));
    }

    private static IndexedPooling IndexedPoolCall(string name, TensorSpec input, AtenArguments args, bool indices)
    {
        bool adaptive = name.StartsWith("adaptive_", StringComparison.Ordinal);
        int rank = name[^(2 + (adaptive ? 0 : "_with_indices".Length))] - '0';
        if (rank is < 1 or > 3 || input.Dimensions.Length - rank is not (1 or 2) ||
            args.Flag("ceil_mode")) throw Unsupported();
        if (adaptive)
        {
            long[] shape = args.Axes("output_size");
            if (shape.Length != rank) throw Invalid();
            return new(shape, indices);
        }

        return new(PoolWindows(OperationKind.MaxPool, rank, args), indices);
    }
}
