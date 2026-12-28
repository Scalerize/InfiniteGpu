using System.IO;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal static partial class ShapeInference
{
    private static TensorLayout Einsum(in ShapeCall call, int index, TensorLayout? declaration)
    {
        if (Attribute(call.Node, "equation")?.S is not { Length: <= 65536 } encoded ||
            call.Inputs.Length == 0) throw Invalid();
        int type = call.Input(0).ElementType;
        var inputs = new long[call.Inputs.Length][];
        for (int i = 0; i < inputs.Length; ++i)
        {
            var input = call.Input(i);
            if (input.ElementType != type) throw Invalid();
            inputs[i] = input.Dimensions;
        }
        try
        {
            var shape = new EinsteinEquation(encoded.ToStringUtf8()).Resolve(inputs);
            return new(type, shape.Dimensions);
        }
        catch (InvalidDataException) { throw Invalid(); }
    }
}
