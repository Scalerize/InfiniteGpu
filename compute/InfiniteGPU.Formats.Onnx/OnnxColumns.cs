using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static ImageColumns? ColumnsCall(NodeProto node, IReadOnlyList<TensorProto?>? parameters)
    {
        if (node.Input.Count != 3 || node.Input.Any(string.IsNullOrEmpty) ||
            node.Output is not [{ Length: > 0 }] || parameters is not [{ } size, { } block] ||
            size.Name != node.Input[1] || block.Name != node.Input[2] ||
            size.DataType != (int)ScalarType.Int64 || block.DataType != (int)ScalarType.Int64 ||
            IndexVector(size, 2) is not { Length: 2 } image || IndexVector(block, 2) is not { Length: 2 } kernel ||
            !Accepts(node, "pads", "strides", "dilations")) return null;
        var pads = Vector(node, "pads");
        var strides = Vector(node, "strides");
        var dilations = Vector(node, "dilations");
        if (node.Attribute.Any(a => a.Ints.Count != (a.Name == "pads" ? 4 : 2))) return null;
        try
        {
            return new(OperationKind.Col2Im, kernel, strides.Length == 0 ? [1, 1] : strides,
                dilations.Length == 0 ? [1, 1] : dilations, pads.Length == 0 ? [0, 0, 0, 0] : pads, image);
        }
        catch (InvalidDataException) { return null; }
    }
}
