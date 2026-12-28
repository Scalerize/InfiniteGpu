using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static DataSelection? ReadSelection(NodeProto node, OperationKind kind, int rank, int projection)
    {
        if (rank is < 0 or > 32 || node.Output.Count is < 1 or > 4 ||
            kind != OperationKind.Unique && node.Output.Count != 1 ||
            (uint)projection >= (uint)node.Output.Count || node.Output[0].Length == 0 ||
            node.Output[projection].Length == 0) return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in node.Output)
            if (name.Length != 0 && (!names.Add(name) || node.Input.Contains(name))) return null;

        if (kind == OperationKind.NonMaxSuppression)
        {
            if (rank != 3 || node.Input.Count is < 2 or > 5 || node.Input[0].Length == 0 ||
                node.Input[1].Length == 0 || !Accepts(node, "center_point_box") ||
                Integer(node, "center_point_box", 0) is not (0 or 1)) return null;
            DetectionInputs parameters = DetectionInputs.None;
            for (int i = 2; i < node.Input.Count; ++i)
                if (node.Input[i].Length != 0) parameters |= (DetectionInputs)(1 << (i - 2));
            return new(kind, centerBoxes: Integer(node, "center_point_box", 0) == 1, parameters: parameters);
        }

        if (node.Input.Count != (kind == OperationKind.Compress ? 2 : 1) || node.Input.Any(string.IsNullOrEmpty))
            return null;
        if (kind == OperationKind.NonZero)
            return rank > 0 && node.Attribute.Count == 0 ? new(kind) : null;
        if (kind == OperationKind.Compress ? !Accepts(node, "axis") : !Accepts(node, "axis", "sorted"))
            return null;
        long? axis = node.Attribute.FirstOrDefault(a => a.Name == "axis")?.I;
        long sorted = Integer(node, "sorted", 1);
        if (axis < -rank || axis >= rank || sorted is not (0 or 1)) return null;
        return new(kind, (int?)axis, sorted != 0, projection);
    }
}
