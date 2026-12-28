using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static AtenBinding BindSeries(LibrarySchema schema, OperationKind kind,
        IReadOnlyList<TensorSpec> inputs, AtenArguments args)
    {
        // Optional prepend/append operands require retaining slot provenance through the whole write.
        // Leave those variants unsupported until both optional positions are tracked.
        if (kind == OperationKind.Difference && inputs.Count != 1) throw Unsupported();
        if (schema.Name == "masked_select_backward")
        {
            if (inputs.Count != 3) throw Invalid();
            var scatter = new TensorSeries(OperationKind.MaskedScatter, variant: true);
            return new(scatter, [1, 2, 0], [], RegionShapes.Infer(scatter, [inputs[1], inputs[2], inputs[0]]));
        }
        var operation = kind switch
        {
            OperationKind.CountNonZero => new TensorSeries(kind, dimensions: args.Axes("dim")),
            OperationKind.ReduceXor when args.Integer("mode") == 0 =>
                new TensorSeries(kind, variant: args.Flag("keepdim"), dimensions: args.Axes("dim")),
            OperationKind.ReduceXor => throw Unsupported(),
            OperationKind.NonZeroStatic => new TensorSeries(kind, count: args.Integer("size"), fill: args.Integer("fill_value", -1)),
            OperationKind.SumToSize => new TensorSeries(kind, dimensions:
                schema.Name == "_grad_sum_to_size" && args.Get("size") is null or AtenNone ?
                    inputs[0].Dimensions.AsSpan() : args.Axes("size")),
            OperationKind.PutFlat => new TensorSeries(kind, variant: args.Flag("accumulate")),
            OperationKind.Trapezoid or OperationKind.CumTrapezoid => new TensorSeries(kind, args.Integer("dim", -1),
                variant: schema.Overload == "x", scale: (float)args.Number("dx", 1)),
            OperationKind.Difference => new TensorSeries(kind, args.Integer("dim", -1), count: args.Integer("n", 1)),
            OperationKind.ValueSelectionGradient => new TensorSeries(kind, args.Integer("dim"), variant: args.Flag("keepdim"),
                dimensions: args.Axes("sizes")),
            OperationKind.MaskedScatterGradient => new TensorSeries(kind, dimensions: args.Axes("sizes")),
            OperationKind.MaskScale => new TensorSeries(kind, scale: (float)args.Number("scale", 1),
                variant: schema.Name == "_masked_scale"),
            _ => new TensorSeries(kind, args.Integer("dim", -1))
        };
        return new(operation, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(operation, [.. inputs]));
    }
}
