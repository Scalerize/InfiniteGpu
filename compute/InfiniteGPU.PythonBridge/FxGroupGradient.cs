using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

internal static class FxGroupGradient
{
    internal static bool Supports(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 3, Name: "group_norm" or "instance_norm" };

    internal static long Cost(ChannelNormalization operation, TensorSpec x, TensorSpec weight)
    {
        long groups = operation.Groups ?? x.Dimensions[1];
        var norm = new ChannelNormalization(OperationKind.GroupNormalization, groups, operation.Epsilon);
        TensorSpec[] inputs = [x, weight, weight];
        var mean = new GroupLayout(norm.Project(1), inputs);
        var inverse = new GroupLayout(norm.Project(2), inputs, 1);
        TensorSpec[] backward = [x, x, mean.Output, inverse.Output, weight];
        long bytes = 2L * x.Bytes + 2L * weight.Bytes + mean.Workspace + inverse.Workspace +
            mean.Output.Bytes + inverse.Output.Bytes;
        for (int port = 0; port < 3; ++port)
        {
            var partial = new GroupLayout(new GroupNormAdjoint(groups, port), backward, port > 0);
            bytes += partial.Workspace + partial.Output.Bytes;
        }
        return bytes;
    }

    internal static void Emit(FxAtenCall call, int[] shape, int g, Func<FxStep, int> append,
        Action<int, int, int> accumulate)
    {
        int x = call.Slots[0];
        var values = call.Arguments.Values;
        long groups = call.Name == "instance_norm" ? shape[1] :
            values.OfType<AtenInteger>().Single(a => a.Name == "num_groups").Value;
        long spatial = shape.Skip(2).Aggregate(1L, (n, d) => checked(n * d));
        AtenArgument[] geometry = [new AtenInteger("N", shape[0]), new AtenInteger("C", shape[1]),
            new AtenInteger("HxW", spatial), new AtenInteger("group", groups)];
        var eps = values.SingleOrDefault(a => a.Name == "eps") ?? new AtenNumber("eps", 1e-5);
        var stats = new FxAtenCall("native_group_norm", "", call.Slots, new([.. geometry, eps]));
        int mean = append(new(FxOp.Aten, x, Call: stats with { Output = 1 }));
        int inverse = append(new(FxOp.Aten, x, Call: stats with { Output = 2 }));
        var adjoint = new FxAtenCall("native_group_norm_backward", "", [g, x, mean, inverse, call.Slots[1]],
            new([.. geometry, new AtenIntegers("output_mask", [1, 1, 1])]));
        for (int i = 0; i < 3; ++i)
        {
            int target = call.Slots[i];
            int gradient = append(new(FxOp.Aten, g, Call: adjoint with { Output = i }));
            accumulate(target, gradient, target);
        }
    }
}
