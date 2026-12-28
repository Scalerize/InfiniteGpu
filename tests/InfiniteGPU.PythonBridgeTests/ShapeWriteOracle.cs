using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ShapeWriteOracle
{
    internal const int Count = 13;

    internal static void Detach(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "private tensor updates", 2, s => s.Name is "detach_" or "fill_diagonal_", Cases);

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));

    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "private shape mutations", Count,
            schema => schema.Name != "_resize_output_" && AtenOperations.IsShapeWrite(schema) && !PrivateMemoryOracle.Includes(schema), Cases);

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        float[] values = [1, -2, 3, 4, 0, -0f];
        float[] transpose = [1, 4, -2, 0, 3, -0f];
        var matrix = new FxTensor(FxElementType.Float32, [2, 3], MemoryMarshal.AsBytes(values.AsSpan()).ToArray());
        var padded = matrix with { Shape = [1, 2, 1, 3] };
        var shape = new AtenIntegers("size", [3, 2]);
        var permutation = new AtenArguments(new AtenInteger("dim0", 0), new AtenInteger("dim1", -1));
        TensorCase sample = (schema.Name, schema.Overload) switch
        {
            ("swapaxes_", "") => new([matrix], new(new AtenInteger("axis0", -2), new AtenInteger("axis1", 1)),
                transpose, [3, 2]),
            ("swapdims_" or "transpose_", "") => new([matrix], permutation, transpose, [3, 2]),
            ("t_", "") => new([matrix], new(), transpose, [3, 2]),
            ("fill_diagonal_", "") => new([matrix], new(new AtenNumber("fill_value", -2.5)),
                [-2.5f, -2, 3, 4, -2.5f, -0f]),
            ("detach_", "") => new([matrix], new(), values),
            ("squeeze_", "dim") => new([padded], new(new AtenInteger("dim", -2)), values, [1, 2, 3]),
            ("squeeze_", "dims") => new([padded], new(new AtenIntegers("dim", [0, -2])), values, [2, 3]),
            ("squeeze_", "") => new([padded], new(), values, [2, 3]),
            ("unsqueeze_", "") => new([matrix], new(new AtenInteger("dim", -2)), values, [2, 1, 3]),
            ("resize_", "") => new([matrix], new(shape), values, [3, 2]),
            ("resize_as_", "") => new([matrix, new(FxElementType.Float32, [3, 2], new byte[24])],
                new(), values, [3, 2]),
            ("as_strided_", "") => new([matrix], new(shape, new AtenIntegers("stride", [2, 1])), values, [3, 2]),
            _ => throw new InvalidDataException("Unknown shape mutation.")
        };
        yield return sample with { SignedZero = true };
    }
}
