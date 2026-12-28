using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static DeformableConvolution? ReadDeformable(NodeProto node)
    {
        if (node.Input.Count is < 3 or > 5 || node.Input.Take(3).Any(string.IsNullOrEmpty) ||
            node.Output is not [{ Length: > 0 }] || node.Input.Contains(node.Output[0]) ||
            !Accepts(node, "strides", "pads", "dilations", "group", "kernel_shape", "offset_group") ||
            node.Attribute.Any(a => a.Type == AttributeProto.Types.AttributeType.Ints &&
                a.Ints.Count != (a.Name == "pads" ? 4 : 2))) return null;
        long group = Integer(node, "group", 1);
        long shared = Integer(node, "offset_group", 1);
        if (group is < 1 or > int.MaxValue || shared is < 1 or > int.MaxValue) return null;
        bool bias = node.Input.Count > 3 && node.Input[3].Length > 0;
        bool mask = node.Input.Count > 4 && node.Input[4].Length > 0;
        try
        {
            var filter = new Convolution(2, group, bias, Vector(node, "strides"), Vector(node, "pads"),
                Vector(node, "dilations"), kernelShape: Vector(node, "kernel_shape"));
            return new DeformableConvolution(filter, (int)shared, mask);
        }
        catch (InvalidDataException) { return null; }
    }
}
