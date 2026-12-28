using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static AtenBinding BindRows(OperationKind kind, IReadOnlyList<TensorSpec> inputs, AtenArguments args)
    {
        PortableOperation operation;
        if (kind == OperationKind.EmbeddingRenorm)
        {
            if (args.Number("norm_type", 0) != 2d) throw Unsupported();
            operation = new EmbeddingRenorm(args.Number("max_norm", double.NaN));
        }
        else
        {
            bool gradient = kind == OperationKind.SegmentGradient;
            if (inputs.Count != (gradient ? 4 : 2) || args.Flag("unsafe")) throw Unsupported();
            SegmentMethod method = args.Get("reduce") switch
            {
                AtenText { Value: "sum" } => SegmentMethod.Sum,
                AtenText { Value: "mean" } => SegmentMethod.Mean,
                AtenText { Value: "prod" } => SegmentMethod.Product,
                AtenText { Value: "max" } => SegmentMethod.Maximum,
                AtenText { Value: "min" } => SegmentMethod.Minimum,
                _ => throw Unsupported()
            };
            float? initial = args.Get("initial") is null or AtenNone ? null : (float)args.Number("initial", 0d);
            operation = new SegmentReduction(method, checked((int)args.Integer("axis")), initial, gradient);
        }
        return new(operation, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(operation, [.. inputs]));
    }
}
