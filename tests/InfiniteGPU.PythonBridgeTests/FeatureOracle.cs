using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class FeatureOracle
{
    internal const int Calls = 7;
    internal const int Outputs = 1;

    internal static bool Supports(LibrarySchema schema) => schema.Name is
        "_new_zeros_with_same_feature_meta" or "_reshape_from_tensor" or "combinations";

    internal static void Exercise(IRegionExecutor executor, LibrarySchema schema) =>
        TensorOracle.Exercise(executor, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "feature shapes and combinations", Calls, Supports, Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        static FxTensor F(int[] shape, params float[] values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        var features = F([3], 4, -2, 4);
        var matrix = F([2,3], 11, 12, 13, 14, 15, 16);
        switch (schema.Name)
        {
            case "combinations":
                yield return new([features], new(), [4, -2, 4, 4, -2, 4], [3,2]);
                yield return new([features], new(new AtenInteger("r", 1)), [4, -2, 4], [3,1]);
                yield return new([features], new(new AtenInteger("r", 3), new AtenFlag("with_replacement", true)),
                    [4,4,4, 4,4,-2, 4,4,4, 4,-2,-2, 4,-2,4, 4,4,4, -2,-2,-2, -2,-2,4, -2,4,4, 4,4,4], [10,3]);
                break;
            case "_reshape_from_tensor":
                var sizes = new FxTensor(FxElementType.Int64, [2], MemoryMarshal.AsBytes(new long[]{3,-1}.AsSpan()).ToArray());
                yield return new([matrix, sizes], new(), [11,12,13,14,15,16], [3,2]);
                break;
            case "_new_zeros_with_same_feature_meta":
                if (!schema.WritesState) yield return new([matrix, features], new(), new float[3], [3]);
                yield return new([matrix, features], new(new AtenInteger("self_num_batch_dims", 1)), new float[6], [2,3]);
                break;
            default: throw new InvalidDataException("Missing shape witness.");
        }
    }
}
