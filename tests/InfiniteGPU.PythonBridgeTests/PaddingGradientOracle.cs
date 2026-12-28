using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class PaddingGradientOracle
{
    internal const int Count = 12;
    internal const int GradientCalls = 36;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "spatial padding backward", Count,
            schema => !schema.WritesState && AtenOperations.Kind(schema) == OperationKind.PaddingGradient, Cases);

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "spatial padding derivatives", GradientCalls,
            schema => !schema.WritesState && AtenOperations.Kind(schema) == OperationKind.Pad &&
                (schema.Name is "pad" || schema.Name.StartsWith("reflection_pad", StringComparison.Ordinal) ||
                 schema.Name.StartsWith("replication_pad", StringComparison.Ordinal)),
            Cases, gradients: true, varySeed: true);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        bool reverse = schema.Name.EndsWith("_backward", StringComparison.Ordinal);
        bool functional = schema.Name == "pad";
        if (functional)
        {
            for (int rank = 1; rank <= 3; ++rank)
                foreach (bool reflect in new[] { false, true })
                    yield return Create(rank, reflect, true);
            yield break;
        }
        string name = reverse ? schema.Name[..^"_backward".Length] : schema.Name;
        foreach (bool batch in new[] { false, true })
            yield return Create(name[^2] - '0', name.StartsWith("reflection", StringComparison.Ordinal), batch);

        TensorCase Create(int rank, bool reflect, bool batch)
        {
            long[] extents = [2, 1, 1, 0, 0, 1];
            long[] pads = extents[..(2 * rank)];
            int[] shape = rank switch { 1 => [2, 3], 2 => [1, 2, 3], _ => [1, 2, 2, 3] };
            int[] size = rank switch { 1 => [2, 6], 2 => [1, 3, 6], _ => [1, 3, 3, 6] };
            if (batch)
            {
                shape = [1, .. shape];
                size = [1, .. size];
            }
            // Independent, explicit border coordinates. Each corner contributes
            // to a single input cell even when that cell lies on multiple edges.
            int[] xs = reflect ? [2, 1, 0, 1, 2, 1] : [0, 0, 0, 1, 2, 2];
            int[] ys = rank == 1 ? [0] : reflect ? [1, 0, 1] : [0, 0, 1];
            int[] zs = rank < 3 ? [0] : reflect ? [0, 1, 0] : [0, 1, 1];
            int[] cells = (from plane in Enumerable.Range(0, rank == 1 ? 2 : 1)
                from z in zs from y in ys from x in xs select ((2 * z + y + plane) * 3 + x)).ToArray();
            float[] values = [.. Enumerable.Range(1, shape.Aggregate(1, (a, b) => a * b)).Select(i => i * .25f)];
            var input = Data(shape, values);
            var args = functional
                ? new AtenArguments(new AtenIntegers("pad", pads), new AtenText("mode", reflect ? "reflect" : "replicate"))
                : new AtenArguments(new AtenIntegers("padding", pads));
            if (!reverse)
                return new([input], args, [.. cells.Select(i => values[i])], size, Functional: functional);

            var slope = new float[cells.Length];
            var expected = new float[values.Length];
            for (int i = 0; i < cells.Length; ++i)
            {
                slope[i] = (i % 5 - 2) * .125f;
                expected[cells[i]] += slope[i];
            }
            return new([Data(size, slope), input], args, expected, shape);
        }

        static FxTensor Data(int[] shape, float[] values) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
    }
}
