using System.Buffers.Binary;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    // All scalar parameters must be immutable. The general shape-dependent operator stays
    // on its native path, including the default limit of zero and empty detections.
    private static TopDetection? ReadDetection(NodeProto node, IReadOnlyList<TensorProto?>? parameters)
    {
        if (node.Input.Count is < 3 or > 5 || node.Input.Take(3).Any(string.IsNullOrEmpty) ||
            node.Output is not [{ Length: > 0 }] || node.Input.Contains(node.Output[0]) ||
            parameters == null || parameters.Count != node.Input.Count ||
            !Accepts(node, "center_point_box") || Integer(node, "center_point_box", 0) is not (0 or 1) ||
            parameters[2] is not { DataType: (int)ScalarType.Int64 } limit || limit.Name != node.Input[2] ||
            IndexVector(limit, 1, scalar: limit.Dims.Count == 0) is not [1]) return null;

        float? overlap = null, score = null;
        for (int i = 3; i < parameters.Count; ++i)
        {
            if (node.Input[i].Length == 0 && parameters[i] == null) continue;
            if (parameters[i] is not { DataType: (int)ScalarType.Float32, Name.Length: > 0 } tensor ||
                tensor.Name != node.Input[i] || tensor.Dims is not ([] or [1]) ||
                ReadLiteral(tensor) is not { } scalar) return null;
            float value = BinaryPrimitives.ReadSingleLittleEndian(scalar.Data.AsSpan());
            if (i == 3) overlap = value;
            else score = value;
        }
        return new TopDetection(Integer(node, "center_point_box", 0) == 1, overlap, score);
    }
}
