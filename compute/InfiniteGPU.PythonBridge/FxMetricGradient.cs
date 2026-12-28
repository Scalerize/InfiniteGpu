using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

internal static class FxMetricGradient
{
    internal static bool Supports(FxAtenCall? call) =>
        call is { Overload: "", Output: 0, Map: null, Slots.Length: 1, Name: "pdist" } or
            { Overload: "", Output: 0, Map: null, Slots.Length: 2, Name: "cdist" };

    internal static long Cost(TensorSpec x, TensorSpec? y, TensorSpec output, bool same)
    {
        if (y == null)
        {
            var packed = new MetricLayout(new(OperationKind.CondensedDistanceGradient), [output, x, output]);
            return 2L * x.Bytes + 2L * output.Bytes + packed.Workspace;
        }
        var op = new VectorMetric(OperationKind.DistanceMatrixGradient);
        var a = new MetricLayout(op, [output, x, y, output]);
        var dims = output.Dimensions.ToArray();
        (dims[^1], dims[^2]) = (dims[^2], dims[^1]);
        var transpose = new TensorSpec(output.Type, dims);
        var b = new MetricLayout(op, [transpose, y, x, transpose]);
        return 2L * x.Bytes + 2L * y.Bytes + 4L * output.Bytes + a.Workspace + b.Workspace + (same ? x.Bytes : 0);
    }

    internal static void Emit(FxAtenCall call, int seed, int output, Func<FxStep, int> append,
        Action<int, int, int> accumulate)
    {
        var power = new AtenArguments(new AtenNumber("p", 2));
        int x = call.Slots[0];
        if (call.Slots.Length == 1)
        {
            int dx = append(new(FxOp.Aten, seed, Call: new("_pdist_backward", "", [seed, x, output], power)));
            accumulate(x, dx, x);
            return;
        }
        int y = call.Slots[1];
        int left = Rows(seed, x, y, output);
        int right = Rows(Transpose(seed), y, x, Transpose(output));
        accumulate(x, left, x);
        accumulate(y, right, y);

        int Rows(int g, int a, int b, int lengths) =>
            append(new(FxOp.Aten, g, Call: new("_cdist_backward", "", [g, a, b, lengths], power)));
        int Transpose(int slot) => append(new(FxOp.Aten, slot, Call: new("transpose_copy", "int", [slot],
            new(new AtenInteger("dim0", -1), new AtenInteger("dim1", -2)))));
    }
}
