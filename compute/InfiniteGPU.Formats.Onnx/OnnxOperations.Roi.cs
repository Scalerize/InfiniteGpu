using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static RoiPooling? ReadRoi(NodeProto node, OperationKind kind, long opset)
    {
        if (node.Input.Count != (kind == OperationKind.MaxRoiPool ? 2 : 3) ||
            node.Input.Any(string.IsNullOrEmpty) || node.Output is not [{ Length: > 0 }] ||
            node.Input.Contains(node.Output[0])) return null;
        float scale = Float(node, "spatial_scale", 1);
        if (!float.IsNormal(scale) || scale < 0) return null;
        if (kind == OperationKind.MaxRoiPool)
        {
            if (!Accepts(node, "pooled_shape", "spatial_scale") ||
                Vector(node, "pooled_shape") is not [long h, long w] ||
                h is < 1 or > int.MaxValue || w is < 1 or > int.MaxValue) return null;
            return RoiPooling.Max((int)h, (int)w, scale);
        }

        if (opset < 10 || !Accepts(node, "mode", "output_height", "output_width",
            "sampling_ratio", "spatial_scale", "coordinate_transformation_mode")) return null;
        long height = Integer(node, "output_height", 1);
        long width = Integer(node, "output_width", 1);
        long ratio = Integer(node, "sampling_ratio", 0);
        if (height is < 1 or > int.MaxValue || width is < 1 or > int.MaxValue ||
            ratio is < 0 or > int.MaxValue) return null;

        var mode = node.Attribute.FirstOrDefault(a => a.Name == "mode")?.S.ToStringUtf8();
        var coordinates = node.Attribute.FirstOrDefault(a => a.Name == "coordinate_transformation_mode")?.S.ToStringUtf8();
        if (mode is not (null or "avg" or "max") ||
            coordinates is not (null or "half_pixel" or "output_half_pixel") ||
            opset < 16 && coordinates != null) return null;
        // Revision 10 has no coordinate mode. Revision 16 changed the default by half a pixel.
        return RoiPooling.Align((int)height, (int)width, scale, (int)ratio,
            halfPixel: opset >= 16 && coordinates != "output_half_pixel", maximum: mode == "max");
    }
}
