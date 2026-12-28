using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class UnpoolOracle
{
    internal const int Count = 8;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "per-channel max unpooling", Count,
            schema => !schema.WritesState && AtenOperations.Kind(schema) == OperationKind.MaxUnpool, Cases);

    internal static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        int rank = schema.Name == "max_unpool2d" ? 2 : 3;
        foreach (bool unbatched in new[] { false, true })
        foreach (bool multidimensional in new[] { false, true })
        {
            int[] prefix = unbatched ? [2] : [1, 2];
            int[] shape = [.. prefix, .. Enumerable.Repeat(1, rank - 1), 2];
            int[] extent = multidimensional
                ? (rank == 3 ? [2, 2, 3] : [2, 3])
                : [.. Enumerable.Repeat(1, rank - 1), 5];
            int volume = extent.Aggregate(1, (a, b) => a * b);
            float[] values = [-2.5f, 5, 7, -1.125f];
            long[] indices = [volume - 1, 1, 0, volume - 1];
            FxTensor[] inputs = [
                new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray()),
                new(FxElementType.Int64, shape, MemoryMarshal.AsBytes(indices.AsSpan()).ToArray())];
            float[] expected = new float[2 * volume];
            expected[volume - 1] = -2.5f;
            expected[1] = 5;
            expected[volume] = 7;
            expected[^1] = -1.125f;
            var size = new AtenIntegers("output_size", Array.ConvertAll(extent, d => (long)d));
            AtenArguments args = rank == 2 ? new(size) :
                new(size, new AtenIntegers("stride", [1, 1, 2]), new AtenIntegers("padding", [0, 0, 0]));
            yield return new(inputs, args, expected, [.. prefix, .. extent]);
        }
    }
}
