using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ArrangementOracle
{
    internal const int Count = 33;
    internal const int GradientCalls = 36;

    internal static bool Includes(LibrarySchema schema) => !schema.WritesState &&
        AtenOperations.Kind(schema) is OperationKind.Stack or OperationKind.Roll or OperationKind.Rot90 or
            OperationKind.FlattenDense or OperationKind.BlockDiagonal or OperationKind.CartesianProduct or OperationKind.ChunkConcat;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void RejectUnsafe()
    {
        var source = new FxTensor(FxElementType.Float32, [2, 3], new byte[24]);
        var rotated = new FxAtenCall("rot90", "", [0], new());
        var reshape = new FxAtenCall("view", "", [1], new(new AtenIntegers("size", [6])));
        var visible = new FxRegion(0, 1, [new(FxOp.Aten, 0, Call: rotated), new(FxOp.Aten, 1, Call: reshape),
            new(FxOp.Aten, 2, Call: new("clone", "", [2], new()))], [3]);
        Reject(() => FxBinding.ForExecution(visible, [source], 4096, false, default));
        var call = new FxAtenCall("stack", "", new int[64], new());
        var many = new FxRegion(0, 1, [.. Enumerable.Repeat(new FxStep(FxOp.Aten, 0, Call: call), 65)],
            [.. Enumerable.Range(1, 65)]);
        var binding = FxBinding.ForExecution(FxGradients.Forward(many), [source], 1 << 20, true, default);
        Reject(() => FxGradients.CheckBackwardBudget(many, binding));

        static void Reject(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("Unsafe view or oversized stack derivative accepted.");
        }
    }

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "axis assembly and permutations", Count, Includes, Cases);

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "axis assembly and permutation derivatives", GradientCalls,
            schema => Includes(schema) && schema.Name is "stack" or "roll" or "rot90",
            Cases, gradients: true, varySeed: true);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        float[] x = [-0f, 2, 3, 4, 5, 6];
        var input = Data([2, 3], x);
        if (schema.Name == "_chunk_cat")
        {
            var other = Data([2, 2], [7, 8, 9, 10]);
            yield return new([input, other], Chunks(1, 2),
                [-0f, 2, 7, 3, 0, 8, 4, 5, 9, 6, 0, 10], [2, 2, 3], true);
            yield return new([input, other], Chunks(0, 3),
                [-0f, 2, 3, 7, 8, 4, 5, 6, 9, 10, 0, 0, 0, 0, 0], [3, 5], true);
            yield return new([Data([1, 2, 2], [1, 2, 3, 4]), Data([1, 1, 3], [5, 6, 7])],
                Chunks(-2, 2), [1, 2, 5, 6, 7, 3, 4, 0, 0, 0], [1, 2, 5], true);

            static AtenArguments Chunks(int axis, int count) =>
                new(new AtenInteger("dim", axis), new AtenInteger("num_chunks", count));
        }
        else if (schema.Name == "flatten_dense_tensors")
        {
            yield return new([input, Data([], [8]), Data([2], [-3, 5])], new(), [.. x, 8, -3, 5], [9], true);
            yield return new([Data([1, 1, 1], [1]), Data([], [-0f])], new(), [1, -0f], [2], true);
        }
        else if (schema.Name == "cartesian_prod")
        {
            yield return new([Data([2], [-1, 4]), Data([3], [3, 5, 6])], new(),
                [-1, 3, -1, 5, -1, 6, 4, 3, 4, 5, 4, 6], [6, 2], true);
            yield return new([Data([1], [-9]), Data([2], [-1, 4]), Data([2], [4, -2])], new(),
                [-9, -1, 4, -9, -1, -2, -9, 4, 4, -9, 4, -2], [4, 3], true);
        }
        else if (schema.Name == "block_diag")
        {
            yield return new([Data([], [3]), Data([2], [7, 9]), Data([2, 1], [5, -6])], new(),
                [3, 0, 0, 0, 0, 7, 9, 0, 0, 0, 0, 5, 0, 0, 0, -6], [4, 4], true);
            yield return new([input], new(), x, [2, 3], true);
        }
        else if (schema.Name is "stack" or "_stack")
        {
            var y = Data([2, 3], [7, 8, 9, 10, 11, 12]);
            var z = Data([2, 3], [13, 14, 15, 16, 17, 18]);
            yield return new([input, y], new(), [.. x, 7, 8, 9, 10, 11, 12], [2, 2, 3], true);
            yield return new([input, y], Axis(1), [-0f, 2, 3, 7, 8, 9, 4, 5, 6, 10, 11, 12], [2, 2, 3], true);
            yield return new([input, y], Axis(-1), [-0f, 7, 2, 8, 3, 9, 4, 10, 5, 11, 6, 12], [2, 3, 2], true);
            yield return new([input, y, z], Axis(-3), [.. x, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18], [3, 2, 3], true);
            yield return new([Data([], [4]), Data([], [-0f])], Axis(0), [4, -0f], [2], true);
            yield return new([input], Axis(-2), x, [2, 1, 3], true);
        }
        else if (schema.Name == "roll")
        {
            yield return Slide([2], [], [5, 6, -0f, 2, 3, 4]);
            yield return Slide([-8], [], [3, 4, 5, 6, -0f, 2]);
            yield return Slide([1, -1], [0, -1], [5, 6, 4, 2, 3, -0f]);
            yield return Slide([3, -1], [-1, 1], [2, 3, -0f, 5, 6, 4]);
            yield return Slide([0], [1], x);
            yield return Slide([-31], [0], [4, 5, 6, -0f, 2, 3]);
        }
        else
        {
            yield return Rotate(0, [0, 1], x);
            yield return Rotate(1, [0, 1], [3, 6, 2, 5, -0f, 4]);
            yield return Rotate(2, [1, 0], [6, 5, 4, 3, 2, -0f]);
            yield return Rotate(-1, [0, -1], [4, -0f, 5, 2, 6, 3]);
            yield return Rotate(5, [-1, -2], [4, -0f, 5, 2, 6, 3]);
            yield return new([input], new(), [3, 6, 2, 5, -0f, 4], [3, 2], true);
        }

        static FxTensor Data(int[] shape, float[] values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        static AtenArguments Axis(long dim) => new(new AtenInteger("dim", dim));
        TensorCase Rotate(int k, long[] dims, float[] expected) => new([input],
            new(new AtenInteger("k", k), new AtenIntegers("dims", dims)), expected, k % 2 == 0 ? [2, 3] : [3, 2], true);
        TensorCase Slide(long[] shifts, long[] dims, float[] expected) => new([input],
            new(new AtenIntegers("shifts", shifts), new AtenIntegers("dims", dims)), expected, [2, 3], true);
    }
}
