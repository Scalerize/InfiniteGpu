using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class WindowOracle
{
    internal const int Count = 9;
    internal const int GradientCalls = 6;

    internal static bool Includes(LibrarySchema schema) => !schema.WritesState &&
        AtenOperations.Kind(schema) is OperationKind.SlidingWindow or OperationKind.WindowGradient;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "sliding windows and reverse projections", Count, Includes, Cases);

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "window copies and first derivatives", GradientCalls,
            schema => schema is { Name: "unfold_copy", Overload: "" }, Cases, gradients: true);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        bool reverse = schema.Name == "unfold_backward";
        yield return Example([4, 2], 0, 2, 1, [3, 2, 2],
            [1, 3, 2, 4, 3, 5, 4, 6, 5, 7, 6, 8], [1, 3, 7, 11, 15, 19, 10, 12]);
        yield return Example([2, 4], -1, 3, 1, [2, 2, 3],
            [1, 2, 3, 2, 3, 4, 5, 6, 7, 6, 7, 8], [1, 6, 8, 6, 7, 18, 20, 12]);
        yield return Example([7], -1, 2, 3, [2, 2], [1, 2, 4, 5], [1, 2, 0, 3, 4, 0, 0]);

        TensorCase Example(int[] source, int axis, int size, int step, int[] windows, float[] values, float[] slopes)
        {
            var input = Enumerable.Range(1, reverse ? values.Length : slopes.Length).Select(i => (float)i).ToArray();
            var tensor = new FxTensor(FxElementType.Float32, reverse ? windows : source,
                MemoryMarshal.AsBytes(input.AsSpan()).ToArray());
            var length = new AtenInteger("size", size);
            var stride = new AtenInteger("step", step);
            AtenArguments attributes = reverse
                ? new(new AtenIntegers("input_sizes", Array.ConvertAll(source, n => (long)n)),
                    new AtenInteger("dim", axis), length, stride)
                : new(new AtenInteger("dimension", axis), length, stride);
            return new([tensor], attributes, reverse ? slopes : values, reverse ? source : windows);
        }
    }
}
