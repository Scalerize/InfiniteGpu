using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

internal static class FxWeightGradient
{
    internal static bool Supports(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 2, Name: "_weight_norm" };

    internal static long Cost(WeightScaling op, TensorSpec v, TensorSpec g)
    {
        var aux = new WeightScalingLayout(new(op.Axis, 1), [v, g]);
        var reverse = new WeightScalingLayout(new(op.Axis, reverse: true), [v, v, g, g], paired: true);
        // dW, V, G, lengths, dV and dG.
        return 3L * v.Bytes + 3L * g.Bytes + aux.Workspace + reverse.Workspace;
    }

    internal static void Emit(FxAtenCall call, int seed, Func<FxStep, int> append, Action<int, int, int> accumulate)
    {
        int v = call.Slots[0], g = call.Slots[1];
        var args = call.Arguments.Values.Length == 0 ? new AtenArguments(new AtenInteger("dim", 0)) : call.Arguments;
        var aux = new FxAtenCall("_weight_norm_interface", "", [v, g], args) { Output = 1 };
        int length = append(new(FxOp.Aten, v, Call: aux));
        var reverse = new FxAtenCall("_weight_norm_interface_backward", "", [seed, v, g, length], args);
        int dv = append(new(FxOp.Aten, seed, Call: reverse));
        int dg = append(new(FxOp.Aten, seed, Call: reverse with { Output = 1 }));
        accumulate(v, dv, v);
        accumulate(g, dg, g);
    }
}
