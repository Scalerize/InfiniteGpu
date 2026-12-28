using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int FractionCases = 8;
    internal const int FractionWrites = 4;
    internal static bool IsFraction(LibrarySchema schema) => schema.Name is
        "fractional_max_pool2d" or "fractional_max_pool3d" or
        "fractional_max_pool2d_backward" or "fractional_max_pool3d_backward";

    private static Sample FractionCase(LibrarySchema schema)
    {
        bool volume = schema.Name.Contains("3d", StringComparison.Ordinal);
        int[] shape = volume ? [1, 4, 4, 4] : [1, 1, 5, 5];
        int[] result = volume ? [1, 2, 2, 2] : [1, 1, 3, 3];
        int cells = volume ? 64 : 25;
        var source = F(shape, [.. Enumerable.Range(0, cells).Select(i => (float)i)]);
        var phase = volume ? F([1, 1, 3], .25f, .5f, .75f) : F([1, 1, 2], .5f, .125f);
        var options = new AtenArguments(new AtenIntegers("kernel_size", volume ? [2, 2, 2] : [2, 2]),
            new AtenIntegers("output_size", volume ? [2, 2, 2] : [3, 3]));
        // In 2D the two samples choose columns 1,3,4 and rows 1,2,4.
        long[] indices = volume ? [21, 23, 29, 31, 53, 55, 61, 63] : [6, 8, 9, 11, 13, 14, 21, 23, 24];
        var positions = I(result, indices);
        if (!schema.Name.EndsWith("_backward", StringComparison.Ordinal))
            return new([source, phase], options, [F(result, [.. indices.Select(i => (float)i)]), positions]);
        var delta = new float[cells];
        for (int i = 0; i < indices.Length; ++i) delta[indices[i]] = i + 1;
        var cotangent = F(result, [.. Enumerable.Range(1, indices.Length).Select(i => (float)i)]);
        return new([cotangent, source, positions], options, [F(shape, delta)]);
    }
}
