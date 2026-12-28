using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static RankedSelection? Selection(NodeProto node, long opset, int rank, TensorProto? parameter)
    {
        if (rank is < 1 or > 32 || node.Output is not [{ Length: > 0 }, { Length: > 0 }] ||
            node.Output[0] == node.Output[1] || node.Input.Any(string.IsNullOrEmpty) ||
            node.Input.Any(name => node.Output.Contains(name))) return null;

        long count;
        if (opset < 10)
        {
            if (node.Input.Count != 1 || parameter != null || !Accepts(node, "axis", "k")) return null;
            count = Integer(node, "k", 0);
        }
        else
        {
            if (node.Input.Count != 2 || parameter == null || parameter.Name != node.Input[1] ||
                parameter.DataType != (int)TensorProto.Types.DataType.Int64 || IndexVector(parameter, 1) is not [var k] ||
                !Accepts(node, "axis", "largest", "sorted") ||
                opset == 10 && node.Attribute.Any(a => a.Name != "axis")) return null;
            count = k;
        }

        long axis = Integer(node, "axis", -1);
        long largest = Integer(node, "largest", 1), sorted = Integer(node, "sorted", 1);
        if (axis < -rank || axis >= rank || count is < 1 or > int.MaxValue ||
            largest is not (0 or 1) || sorted is not (0 or 1)) return null;
        return new(axis, (int)count, largest == 1, sorted == 1);
    }
}
