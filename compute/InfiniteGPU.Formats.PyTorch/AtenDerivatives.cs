using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.OperationKind;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static ActivationGradient Derivative(OperationKind kind, AtenArguments args)
    {
        return kind switch
        {
            ThresholdGradient => new(kind, Number("threshold")),
            ShrinkGradient => new(kind, Number("lambd")),
            HardTanhGradient => new(kind, Number("min_val"), Number("max_val")),
            SoftplusGradient => new(kind, Number("beta"), Number("threshold")),
            LeakyReluGradient when args.Flag("self_is_result") && Number("negative_slope") < 0 => throw Unsupported(),
            LeakyReluGradient => new(kind, Number("negative_slope")),
            EluGradient when args.Number("scale", 0) == 1 && args.Number("input_scale", 0) == 1 =>
                new(args.Flag("is_result") ? EluResultGradient : EluGradient, Number("alpha")),
            EluGradient => throw Unsupported(),
            GeluGradient => args.Get("approximate") switch
            {
                null or AtenText { Value: "none" } => new(GeluGradient),
                AtenText { Value: "tanh" } => new(TanhGeluGradient),
                _ => throw Unsupported()
            },
            _ => new(kind)
        };

        float Number(string name) => FloatLiteral(args.Get(name));
    }
}
