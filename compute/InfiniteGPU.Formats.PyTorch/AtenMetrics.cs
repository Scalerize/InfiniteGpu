using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static AtenBinding BindMetric(OperationKind kind, IReadOnlyList<TensorSpec> inputs, AtenArguments args,
        bool product)
    {
        if (args.Number("p", 2) != 2) throw Unsupported();
        if (kind == OperationKind.DistanceMatrix)
        {
            long mode = args.Integer("compute_mode");
            if (mode is < 0 or > 2 || inputs.Any(x => x.Dimensions.Length < 2)) throw Invalid();
            product |= mode == 1 || mode == 0 && inputs.Any(t => t.Dimensions[^2] > 25);
        }
        var op = kind switch
        {
            OperationKind.CosineSimilarity => new VectorMetric(kind, args.Integer("dim", 1), (float)args.Number("eps", 1e-8)),
            OperationKind.PairwiseDistance => new VectorMetric(kind, epsilon: (float)args.Number("eps", 1e-6),
                keepDimensions: args.Flag("keepdim")),
            OperationKind.DistanceMatrix => new VectorMetric(kind, useProduct: product),
            _ => new VectorMetric(kind)
        };
        var layout = new MetricLayout(op, inputs);
        return new(op, [.. Enumerable.Range(0, inputs.Count)], [], layout.Output);
    }
}
