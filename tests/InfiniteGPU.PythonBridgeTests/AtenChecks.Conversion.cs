using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class AtenChecks
{
    private static void ExerciseConversion(RegionRuntime executor, LibrarySchema schema, OperationKind kind)
    {
        bool inferred = kind == OperationKind.CastLike;
        bool integer = schema.Name == "_cast_Long";
        var destination = integer ? ScalarType.Int64 : ScalarType.Float32;
        var source = new TensorSpec(ScalarType.Bool, [2, 2]);
        TensorSpec[] inputs = inferred ? [source, new(destination, [1])] : [source];
        var args = schema.Attributes.Any(a => a.Name == "dtype")
            ? new AtenArguments(new AtenType("dtype", destination)) : new AtenArguments();
        var binding = AtenOperations.BindCall(schema, inputs, args);
        if (binding.Operation.Kind != kind || binding.Result.Type != destination)
            throw new InvalidDataException("Incorrect conversion type.");
        var program = new InfiniteGPU.Runtime.TensorRegion(inputs,
            [new(binding.Operation, [.. binding.Operands])], [inputs.Length], 4096);
        byte[] sourceBytes = [1, 0, 0, 1];
        byte[][] data = inferred ? [sourceBytes, BitConverter.GetBytes(123f)] : [sourceBytes];
        var result = executor.Execute(program, data, default, default).Tensors.Single();
        if (integer ? !MemoryMarshal.Cast<byte, long>(result).SequenceEqual([1L, 0, 0, 1]) :
            !MemoryMarshal.Cast<byte, float>(result).SequenceEqual([1f, 0, 0, 1]))
            throw new InvalidDataException("Tensor conversion changed a logical value.");
    }
}
