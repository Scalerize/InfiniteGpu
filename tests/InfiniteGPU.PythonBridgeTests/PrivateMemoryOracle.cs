using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class PrivateMemoryOracle
{
    internal const int Calls = 8;
    internal const int Writes = 5;
    internal const int Outputs = 1;

    internal static bool Includes(LibrarySchema schema) => (schema.Name, schema.Overload) is
        ("copy_", "Tensor" or "int" or "float") or ("set", "source_Tensor" or "source_Tensor_out") or
        ("set_", "source_Tensor" or "source_Tensor_storage_offset") or ("narrow", "Tensor");

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "private assignments and indexed views", Calls, Includes, Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        static FxTensor F(float[] data) =>
            new(FxElementType.Float32, [2, 3], MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
        var destination = F([1, 2, 3, 4, 5, 6]);
        float[] values = [-.125f, -2, 3, 5, .25f, 35];
        if (schema.Name == "narrow")
        {
            yield return new([destination, new(FxElementType.Int64, [], BitConverter.GetBytes(-2L))],
                new(new AtenInteger("dim", -1), new AtenInteger("length", 2)), [2, 3, 5, 6], [2, 2]);
            yield break;
        }
        yield return schema.Overload switch
        {
            "float" => new([destination], new(new AtenNumber("other", -.25)), [.. Enumerable.Repeat(-.25f, 6)]),
            "int" => new([destination], new(new AtenInteger("other", -7)), [.. Enumerable.Repeat(-7f, 6)]),
            "source_Tensor_storage_offset" => new([destination, F(values)], new(
                new AtenInteger("storage_offset", 0), new AtenIntegers("size", [2, 3]),
                new AtenIntegers("stride", [3, 1])), values),
            _ => new([destination, F(values)], new(), values)
        };
    }
}
