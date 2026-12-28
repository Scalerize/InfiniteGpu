using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class HostTransferOracle
{
    internal const int Count = 15;
    internal const int Destinations = 1;

    internal static bool Includes(LibrarySchema schema) => AtenOperations.IsHostTransfer(schema) ||
        schema is { Name: "lift", Overload: "out" } or { Name: "_ncf_view" or "_ncf_unsqueeze" };

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "private CPU transfers", Count, Includes, Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        float[] values = [1.5f, -2f, 3f, float.PositiveInfinity, 0f, -0f];
        var matrix = new FxTensor(FxElementType.Float32, [2, 3], MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        if (schema.Name == "_ncf_unsqueeze")
        {
            yield return new([new(FxElementType.Float32, [6], matrix.Data)], new(new AtenInteger("ndim", 4)),
                values, [1, 6, 1, 1], SignedZero: true);
            yield break;
        }
        if (schema.Name == "_ncf_view")
        {
            yield return new([matrix], new(new AtenIntegers("input_shape", [2, 3, 5, 7]),
                new AtenInteger("normalized_ndim", 2)), values, [2, 3, 1, 1], SignedZero: true);
            yield break;
        }
        var host = new AtenText("device", "cpu");
        var type = new AtenType("dtype", ScalarType.Float32);
        var args = (schema.Name, schema.Overload) switch
        {
            ("to", "device" or "prim_Device") => new AtenArguments(host, type),
            ("to", "prim_dtype") => new AtenArguments(type, new AtenFlag("copy", true)),
            ("to", "prim_other") => new AtenArguments(new AtenFlag("non_blocking", false)),
            ("as_tensor", "") => new AtenArguments(type, host),
            ("_autocast_to_full_precision", "") => new AtenArguments(new AtenFlag("cuda_enabled", false),
                new AtenFlag("cpu_enabled", true)),
            _ => new AtenArguments()
        };
        yield return new([matrix], args, values, SignedZero: true);
    }
}
