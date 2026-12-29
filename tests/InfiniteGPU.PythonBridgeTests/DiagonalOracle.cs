using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class DiagonalOracle
{
    internal const int Count = 21;
    internal const int GradientCalls = 24;

    internal static bool Includes(LibrarySchema schema) => !schema.WritesState &&
        // DenseViewFixture checks diagflat's flattening and offset on a rank-three input.
        !(schema is { Name: "diagflat", Overload: "" } && ArithmeticOracle.Includes(schema)) &&
        AtenOperations.Kind(schema) is OperationKind.Diagonal or OperationKind.DiagonalEmbedding or
            OperationKind.DiagonalScatter or OperationKind.Trace or OperationKind.TraceGradient;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "matrix diagonal, trace and derivatives", Count, Includes, Cases);

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "diagonal projections and first derivatives", GradientCalls,
            schema => !schema.WritesState && schema.Overload.Length == 0 &&
                schema.Name is "diag" or "diagonal_copy" or "diag_embed" or "trace" or "diagonal_scatter",
            Cases, gradients: true);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        var matrix = Tensor([3, 4], Enumerable.Range(1, 12).Select(i => (float)i).ToArray());
        var batch = Tensor([2, 3, 4], Enumerable.Range(1, 24).Select(i => (float)i).ToArray());
        var offset = new AtenInteger("offset", -1);
        var row = new AtenInteger("dim1", -1);
        var column = new AtenInteger("dim2", 0);
        var axes = new AtenArguments(offset, row, column);
        // [2,3,4], axes (2,0), offset -1. The middle axis remains, then the line.
        float[] line = [2, 15, 6, 19, 10, 23];
        int[] positions = [1, 14, 5, 18, 9, 22];
        float[] updates = [16, -0f, 4, -2, float.NaN, float.PositiveInfinity];
        var changes = Tensor([3, 2], updates);
        switch (schema.Name)
        {
            case "diag":
                yield return new([matrix], new(), [1, 6, 11], [3]);
                yield return new([matrix], new(new AtenInteger("diagonal", 1)), [2, 7, 12], [3]);
                yield return new([Tensor([2], [-0f, 4])], new(new AtenInteger("diagonal", -1)),
                    [0, 0, 0, -0f, 0, 0, 0, 4, 0], [3, 3], SignedZero: true);
                break;
            case "diagonal" or "diagonal_copy" or "linalg_diagonal":
                if (schema.Name == "linalg_diagonal")
                    yield return new([batch], new(), [1, 6, 11, 13, 18, 23], [2, 3]);
                else yield return new([batch], new(), [1, 17, 2, 18, 3, 19, 4, 20], [4, 2]);
                yield return new([batch], axes, line, [3, 2]);
                yield return new([matrix], new(offset), [5, 10], [2]);
                break;
            case "diag_embed":
                yield return new([Tensor([2], [-1, 2])], new(), [-1, 0, 0, 2], [2, 2]);
                var embedded = new float[27];
                for (int i = 0; i < changes.Shape[0]; i++)
                {
                    embedded[3 * i + 1] = updates[2 * i];
                    embedded[9 + 3 * i + 2] = updates[2 * i + 1];
                }
                yield return new([changes], axes, embedded, [3, 3, 3], SignedZero: true);
                break;
            case "diagonal_scatter":
                yield return new([matrix, Tensor([3], [-2, -3, -4])], new(),
                    [-2, 2, 3, 4, 5, -3, 7, 8, 9, 10, -4, 12]);
                var replaced = Enumerable.Range(1, 24).Select(i => (float)i).ToArray();
                for (int i = 0; i < updates.Length; i++) replaced[positions[i]] = updates[i];
                yield return new([batch, changes], axes, replaced, SignedZero: true);
                break;
            case "diagonal_backward":
                var projected = new float[24];
                for (int i = 0; i < updates.Length; i++) projected[positions[i]] = updates[i];
                yield return new([changes], new(new AtenIntegers("input_sizes", [2, 3, 4]), offset, row, column),
                    projected, [2, 3, 4], SignedZero: true);
                break;
            case "trace":
                yield return new([matrix], new(), [18], []);
                yield return new([Tensor([3, 3], [16777216, 0, 0, 0, 1, 0, 0, 0, -16777216])], new(), [1], []);
                break;
            case "trace_backward":
                yield return new([Tensor([], [-2])], new(new AtenIntegers("sizes", [3, 4])),
                    [-2, 0, 0, 0, 0, -2, 0, 0, 0, 0, -2, 0], [3, 4]);
                yield return new([Tensor([], [-0f])], new(new AtenIntegers("sizes", [2, 1])),
                    [-0f, 0], [2, 1], SignedZero: true);
                break;
            default:
                throw new InvalidDataException("Unknown diagonal signature.");
        }

        static FxTensor Tensor(int[] shape, float[] values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }
}
