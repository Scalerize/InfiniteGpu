using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class InsertionOracle
{
    internal const int Count = 22;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "sorted insertion", Count,
            schema => !schema.WritesState && AtenOperations.Kind(schema) == OperationKind.SearchSorted, Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        bool bucket = schema.Name == "bucketize", scalar = schema.Overload == "Scalar";
        const long id = (1L << 55) + 1;
        foreach (bool right in new[] { false, true })
        foreach (bool wide in new[] { false, true })
        {
            FxTensor bounds = wide ? Longs([5], [long.MinValue, id - 1, id, id + 1, long.MaxValue])
                : bucket ? Floats([4], [float.NegativeInfinity, -0f, .125f, float.PositiveInfinity])
                : Floats([5], [float.NegativeInfinity, -0f, 0f, .125f, float.PositiveInfinity]);
            List<AtenArgument> args = [];
            if (bucket || wide) args.Add(new AtenFlag("right", right));
            else args.Add(new AtenText("side", right ? "right" : "left"));
            TensorCase sample;
            if (scalar)
            {
                args.Add(new AtenInteger("self", wide ? id : 0));
                long expected = wide ? (right ? 3 : 2) : right ? (bucket ? 2 : 3) : 1;
                sample = new([bounds], new([.. args]), [], []) { Integers = [expected] };
            }
            else
            {
                FxTensor queries = wide ? Longs([2, 3], [long.MinValue, id - 1, id, id + 1, id + 2, long.MaxValue])
                    : Floats([2, 3], [float.NaN, float.NegativeInfinity, 0f, .125f, 4, float.PositiveInfinity]);
                long[] expected = wide ? right ? [1, 2, 3, 4, 4, 5] : [0, 1, 2, 3, 4, 4]
                    : bucket ? right ? [4, 1, 2, 3, 3, 4] : [4, 0, 1, 2, 3, 3]
                    : right ? [5, 1, 3, 4, 4, 5] : [5, 0, 1, 3, 4, 4];
                sample = new(bucket ? [queries, bounds] : [bounds, queries], new([.. args]), [], [2, 3])
                    { Integers = expected };
            }
            yield return sample;
            if (right && !wide) yield return sample with { Functional = true };
        }
        if (bucket || scalar) yield break;
        foreach (bool right in new[] { false, true })
            yield return new([Floats([2, 3], [0, 1, 1, .25f, 3, 7]), Floats([2, 2], [1, 0, .125f, 5])],
                new(new AtenFlag("right", right)), [], [2, 2]) { Integers = right ? [3, 1, 0, 2] : [1, 0, 0, 2] };
    }

    internal static FxTensor Longs(int[] shape, long[] values) =>
        new(FxElementType.Int64, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static FxTensor Floats(int[] shape, float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
