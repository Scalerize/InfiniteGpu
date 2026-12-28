using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static AtenBinding BindClassification(LibrarySchema schema, OperationKind kind,
        IReadOnlyList<TensorSpec> inputs, AtenArguments arguments, int output)
    {
        bool gradient = kind == OperationKind.NegativeLogLikelihoodGradient;
        int rank = inputs[gradient ? 1 : 0].Dimensions.Length;
        if (schema.Name switch
        {
            "nll_loss" or "nll_loss_forward" or "nll_loss_backward" => rank != 2,
            "nll_loss2d" or "nll_loss2d_forward" or "nll_loss2d_backward" => rank != 4,
            _ => rank < 2
        }) throw Unsupported();
        if (arguments.Number("label_smoothing", 0) != 0) throw Unsupported();
        var reduction = arguments.Integer("reduction", 1) switch
        {
            0 => LossReduction.None, 1 => LossReduction.Mean, 2 => LossReduction.Sum, _ => throw Invalid()
        };
        if ((gradient || schema.Outputs.Length == 2) && reduction != LossReduction.Mean) throw Unsupported();
        var op = new ClassIndexLoss(kind, reduction, arguments.Integer("ignore_index", -100),
            weighted: inputs.Count == (gradient ? 5 : 3), returnWeight: output == 1);
        return new(op, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(op, [.. inputs]));
    }
}
