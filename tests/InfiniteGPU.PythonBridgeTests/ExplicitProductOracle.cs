using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ExplicitProductOracle
{
    internal const int Destinations = 4;
    internal const int Count = 2 * Destinations;

    internal static bool Includes(LibrarySchema schema) =>
        schema is { Name: "mm" or "bmm" or "addmm" or "baddbmm", Overload: "dtype" or "dtype_out" };

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "FP32 products with explicit output type", Count, Includes, Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        bool batch = schema.Name is "bmm" or "baddbmm";
        bool affine = schema.Name is "baddbmm" or "addmm";
        int[] dimensions = batch ? [2, 2, 2] : [2, 2];
        FxTensor Tensor(params float[] values) => new(FxElementType.Float32, dimensions,
            MemoryMarshal.AsBytes(values.AsSpan(0, batch ? 8 : 4)).ToArray());
        var left = Tensor(1, 2, 3, 4, 2, -1, 0, 3);
        var right = Tensor(4, 1, -2, 3, 1, 2, 3, 4);
        var bias = Tensor(1, -3, 2, 4, 1, 0, -1, 2);
        float[] product = [0, 7, 4, 15, -1, 0, 9, 12];
        float[] sum = [1, 4, 6, 19, 0, 0, 8, 14];
        yield return new(affine ? [bias, left, right] : [left, right],
            new(new AtenType("out_dtype", ScalarType.Float32)), (affine ? sum : product)[..(batch ? 8 : 4)]);
    }
}
