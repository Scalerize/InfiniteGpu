using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class AtenChecks
{
    private static void ExerciseSelection(RegionRuntime executor, LibrarySchema schema)
    {
        var input = new TensorSpec(ScalarType.Float32, [2, 4]);
        var arguments = schema.Name == "topk" ? new AtenArguments(new AtenInteger("k", 2)) :
            schema.Overload == "stable" ? new AtenArguments(new AtenFlag("stable", true)) : new AtenArguments();
        var steps = Enumerable.Range(0, schema.Outputs.Length).Select(i =>
            new RegionStep(AtenOperations.BindCall(schema, [input], arguments, output: i).Operation, [0])).ToArray();
        var region = new InfiniteGPU.Runtime.TensorRegion([input], steps, Enumerable.Range(1, steps.Length).ToArray(), 4096);
        float[] numbers = [2, -3, 5, 5, float.PositiveInfinity, 4, float.NaN, -4];
        var result = executor.Execute(region, [MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray()], default, default).Tensors;
        long[] indices = schema.Name == "topk" ? [2, 3, 2, 0] : [1, 0, 2, 3, 3, 1, 0, 2];
        if (!MemoryMarshal.Cast<byte, long>(result[^1]).SequenceEqual(indices))
            throw new InvalidDataException("Incorrect rank indices.");
        if (result.Length == 1) return;
        var values = MemoryMarshal.Cast<byte, float>(result[0]);
        for (int i = 0; i < indices.Length; i++)
            if (!values[i].Equals(numbers[i / (indices.Length / 2) * 4 + indices[i]]))
                throw new InvalidDataException("Ranking result and indices disagree.");
    }
}
