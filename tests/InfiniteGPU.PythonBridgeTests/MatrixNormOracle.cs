using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class MatrixNormOracle
{
    internal const int Count = 16;
    internal const int InPlace = 1;
    internal const int Outputs = 1;

    internal static bool Matches(LibrarySchema schema) =>
        schema.Name is "renorm" or "renorm_" or "vander" or "linalg_vander" ||
        schema is { Name: "linalg_norm", Overload: "ord_str" } or
                  { Name: "linalg_matrix_norm", Overload: "" };

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "matrix norms and Vandermonde bases", Count, Matches, Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        switch (schema.Name)
        {
            case "vander":
                yield return new([Data([3], 2, 0, -3)], new(), [4, 2, 1, 0, 0, 1, 9, -3, 1], [3, 3]);
                yield return new([Data([2], 2, -3)], new(new AtenInteger("N", 4), new AtenFlag("increasing", true)),
                    [1, 2, 4, 8, 1, -3, 9, -27], [2, 4]);
                break;
            case "linalg_vander":
                yield return new([Data([3], 2, 0, -3)], new(), [1, 2, 4, 1, 0, 0, 1, -3, 9], [3, 3]);
                yield return new([Data([2, 1], 2, -3)], new(new AtenInteger("N", 4)),
                    [1, 2, 4, 8, 1, -3, 9, -27], [2, 1, 4]);
                break;
            case "renorm" or "renorm_":
                yield return new([Data([2, 2], 0, 1, 6, 8)], Limit(0), [0, 1, 3, 4]);
                yield return new([Data([2, 2, 2], 0, 6, 0, 8, -3, 0, 4, 0)], Limit(-1),
                    [0, 3, 0, 4, -3, 0, 4, 0]);
                break;
            case "linalg_norm":
                yield return new([Data([2, 2], 3, 0, 0, -4)], new(new AtenText("ord", "fro")), [5], []);
                yield return new([Data([2, 2, 2], 3, 0, 0, -4, 0, 6, 8, 0)], new(new AtenText("ord", "fro"),
                    new AtenIntegers("dim", [-1, 1]), new AtenFlag("keepdim", true)), [5, 10], [2, 1, 1]);
                break;
            case "linalg_matrix_norm":
                var matrix = Data([2, 3], 1, -2, 3, 4, 5, 0);
                yield return new([matrix], new(new AtenInteger("ord", 1)), [7], []);
                yield return new([matrix], new(new AtenInteger("ord", -1)), [3], []);
                yield return new([matrix], new(new AtenInteger("ord", 1), new AtenIntegers("dim", [-1, 0]),
                    new AtenFlag("keepdim", true)), [9], [1, 1]);
                yield return new([Data([2, 2, 2], 1, 2, 3, 4, float.NaN, 1, 2, 3)],
                    new(new AtenInteger("ord", -1), new AtenIntegers("dim", [1, -1])), [4, float.NaN], [2]);
                break;
            default: throw new InvalidDataException("Unexpected matrix operation.");
        }

        static AtenArguments Limit(long dim) =>
            new(new AtenInteger("dim", dim), new AtenInteger("p", 2), new AtenInteger("maxnorm", 5));

        static FxTensor Data(int[] shape, params float[] values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }
}
