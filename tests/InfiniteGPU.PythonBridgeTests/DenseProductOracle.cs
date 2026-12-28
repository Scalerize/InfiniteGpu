using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class DenseProductOracle
{
    internal const int Count = 25;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "dense products", Count,
            schema => !schema.WritesState && AtenOperations.Kind(schema) is OperationKind kind &&
                (DenseContraction.Supports(kind) || schema.Name is "tensordot" or "_addmm_activation"), Cases);

    internal static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        var a = Data([2, 2], 1, 2, 3, 4);
        var b = Data([2, 2], 2, 1, -1, 3);
        var c = Data([2, 2], 2, 0, 1, -1);
        switch (schema.Name)
        {
            case "_addmm_activation":
                yield return new([Data([2, 2], -2, 3, -1, -3), a, b], new(), [0, 10, 1, 12], [2, 2]);
                yield return new([Data([2], 1, 4), a, b],
                    new(new AtenInteger("alpha", 2), new AtenInteger("beta", -1)), [0, 10, 3, 26], [2, 2]);
                yield return new([Data([2, 2], 0, 5, -14, -3), a, b], new(new AtenFlag("use_gelu", true)),
                    [0, 12, 0, 12], [2, 2]);
                break;
            case "tensordot":
                yield return new([a, b], Axes([-1], [0]), [0, 7, 2, 15], [2, 2]);
                yield return new([a, b], Axes([0, 1], [0, 1]), [13], []);
                yield return new([a, b], Axes([1, 0], [0, 1]), [15], []);
                yield return new([Data([2], 1, -2), Data([3], 3, 0, -1)], Axes([], []),
                    [3, 0, -1, -6, -0f, 2], [2, 3], SignedZero: true);
                break;
            case "kron":
                yield return new([a, Data([1], -2)], new(), [-2, -4, -6, -8], [2, 2]);
                yield return new([a, b], new(), [2, 1, 4, 2, -1, 3, -2, 6, 6, 3, 8, 4, -3, 9, -4, 12], [4, 4]);
                yield return new([Data([2], -2, 3), b], new(), [-4, -2, 6, 3, 2, -6, -3, 9], [2, 4]);
                yield return new([Data([], -2), b], new(), [-4, -2, 2, -6], [2, 2]);
                break;
            case "linalg_cross" or "cross":
                var left = Data([2, 3], 1, 2, 3, -1, 0, 1);
                var right = Data([2, 3], 4, 5, 6, 2, 0, 3);
                yield return new([left, right], new(), [-3, 6, -3, 0, 5, -0f], [2, 3]);
                yield return new([left, Data([1, 3], 4, 5, 6)], new(new AtenInteger("dim", -1)),
                    [-3, 6, -3, -5, 10, -5], [2, 3]);
                yield return new([Data([3, 2], 1, -1, 2, 0, 3, 1), Data([3, 2], 4, 2, 5, 0, 6, 3)],
                    new(new AtenInteger("dim", 0)), [-3, 0, 6, 5, -3, -0f], [3, 2]);
                break;
            case "bilinear":
                var weight = Data([2, 2, 2], 1, 0, 0, 1, 0, 1, 1, 0);
                yield return new([a, b, weight], new(), [4, 5, 9, 5], [2, 2]);
                yield return new([a, b, weight], new(), [4, 5, 9, 5], [2, 2], Functional: true);
                yield return new([a with { Shape = [2, 1, 2] }, b with { Shape = [2, 1, 2] }, weight,
                    Data([2], 1, -2)], new(), [5, 3, 10, 3], [2, 1, 2]);
                yield return new([Data([2], 3, 4), Data([2], -1, 3), weight], new(), [9, 5], [2]);
                break;
            case "linalg_multi_dot" or "chain_matmul":
                yield return new([a, b, c], new(), [7, -7, 19, -15], [2, 2]);
                if (schema.Name == "linalg_multi_dot")
                {
                    yield return new([Data([2], 1, 2), b, Data([2], 1, -1)], new(), [-7], []);
                    yield return new([a, b, c, Data([2], 1, 1)], new(), [0, 4], [2]);
                }
                break;
            default: throw new InvalidDataException("Unknown dense case.");
        }

        static AtenArguments Axes(long[] first, long[] last) =>
            new(new AtenIntegers("dims_self", first), new AtenIntegers("dims_other", last));
    }

    private static FxTensor Data(int[] shape, params float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
