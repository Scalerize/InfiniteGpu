using InfiniteGPU.Formats.PyTorch;

namespace InfiniteGPU.PythonBridge;

/// <summary>Bind only reviewed functional overloads. A gradient is a regular typed ATen
/// operation, so both sides validate it and the same lowering can serve an imported graph.</summary>
internal static class FxActivationGradient
{
    internal static bool Supports(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 1, Name:
            "glu" or
            "abs" or "absolute" or "threshold" or "relu" or "leaky_relu" or "relu6" or "hardtanh" or "hardswish" or "hardsigmoid" or
            "gelu" or "silu" or "mish" or "softplus" or "elu" or "softshrink" or "hardshrink" };

    internal static FxStep Create(FxStep step, int gradient, int result)
    {
        int input = step.Input;
        if (step.Op == FxOp.Relu) return Threshold();
        if (step.Op == FxOp.Tanh) return Call("tanh_backward", result);
        if (step.Op == FxOp.Sigmoid) return Call("sigmoid_backward", result);
        if (step.Op != FxOp.Aten || !Supports(step.Call))
            throw new NotSupportedException("Unsupported FX activation.");
        var call = step.Call!;
        return call.Name switch
        {
            "relu" => Threshold(),
            "glu" => Call("glu_backward", input, Array.Find(call.Arguments.Values, a => a.Name == "dim") ??
                new AtenInteger("dim", -1)),
            "threshold" => Call("threshold_backward", input, Value("threshold", 0)),
            "relu6" => Call("hardtanh_backward", input, new AtenInteger("min_val", 0), new AtenInteger("max_val", 6)),
            "hardtanh" => Call("hardtanh_backward", input, Value("min_val", -1), Value("max_val", 1)),
            "leaky_relu" => Call("leaky_relu_backward", input, Value("negative_slope", .01), new AtenFlag("self_is_result", false)),
            "gelu" => Call("gelu_backward", input, call.Arguments.Values),
            "elu" => Call("elu_backward", input, Value("alpha", 1), Value("scale", 1), Value("input_scale", 1),
                new AtenFlag("is_result", false)),
            "softplus" => Call("softplus_backward", input, Value("beta", 1), Value("threshold", 20)),
            "softshrink" or "hardshrink" => Call(call.Name + "_backward", input, Value("lambd", .5)),
            _ => Call(call.Name + "_backward", input)
        };

        FxStep Threshold() => Call("threshold_backward", input, new AtenInteger("threshold", 0));

        AtenArgument Value(string name, double fallback) =>
            Array.Find(call.Arguments.Values, a => a.Name == name) ?? new AtenNumber(name, fallback);

        FxStep Call(string name, int argument, params AtenArgument[] args) =>
            new(FxOp.Aten, gradient, Call: new(name, "", [gradient, argument], new(args)));
    }
}
