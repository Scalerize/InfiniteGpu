using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class SliceUpdateOracle
{
    internal const int Count = 12;
    internal const int GradientCalls = 30;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "slice updates", Count,
            // DenseViewFixture supplies the size and stride vectors for as_strided_scatter.
            s => !s.WritesState && !(s is { Name: "as_strided_scatter", Overload: "" } && ArithmeticOracle.Includes(s)) &&
                AtenOperations.Kind(s) is OperationKind.SliceGradient or OperationKind.SliceScatter,
            Cases);

    internal static void Gradients(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "slice derivatives", GradientCalls,
            s => !s.WritesState && s.Name is "narrow_copy" or "slice_copy" or "select_copy" or
                "slice_scatter" or "select_scatter", Cases, gradients: true, varySeed: true);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        bool single = schema.Name.StartsWith("select_", StringComparison.Ordinal);
        bool narrow = schema.Name == "narrow_copy";
        bool adjoint = schema.Name.EndsWith("_backward", StringComparison.Ordinal);
        bool copy = schema.Name.EndsWith("_copy", StringComparison.Ordinal);
        int[] shape = [2, 3, 4];
        float[] x = [.. Enumerable.Range(1, 24).Select(i => (float)i)];
        for (int axis = 0; axis < 3; ++axis)
        {
            int extent = shape[axis];
            int[] updates = single ? [.. shape.Where((_, d) => d != axis)] : [.. shape];
            if (!single) updates[axis] = narrow ? extent - 1 : (extent + 1) / 2;
            var arguments = new List<AtenArgument> { new AtenInteger("dim", axis - shape.Length) };
            if (adjoint) arguments.Add(new AtenIntegers("input_sizes", [2, 3, 4]));
            if (single)
                arguments.Add(new AtenInteger("index", -1));
            else if (narrow)
            {
                arguments.Add(new AtenInteger("start", 1));
                arguments.Add(new AtenInteger("length", extent - 1));
            }
            else
            {
                arguments.Add(new AtenInteger("start", -extent));
                arguments.Add(new AtenInteger("end", long.MaxValue));
                arguments.Add(new AtenInteger("step", 2));
            }
            var expected = adjoint ? new float[x.Length] : (float[])x.Clone();
            var source = new List<float>();
            for (int i = 0; i < x.Length; ++i)
            {
                int row = axis switch { 0 => i / 12, 1 => i / 4 % 3, _ => i % 4 };
                if (single ? row != extent - 1 : narrow ? row == 0 : row % 2 != 0) continue;
                source.Add(copy ? x[i] : -source.Count - 1);
                expected[i] = source[^1];
            }
            var patch = Data(updates, [.. source]);
            var tensor = Data(shape, x);
            yield return copy
                ? new([tensor], new([.. arguments]), [.. source], updates)
                : new(adjoint ? [patch] : [tensor, patch], new([.. arguments]), expected, shape);
        }
    }

    private static FxTensor Data(int[] shape, float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
}
