using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerRoi(NodeProto node, RoiPooling roi)
    {
        node.Attribute.Add(Float("spatial_scale", roi.Scale));
        if (!roi.Interpolated)
        {
            node.Attribute.Add(Vector("pooled_shape", [roi.Height, roi.Width]));
            return;
        }

        node.Attribute.Add(Integer("output_height", roi.Height));
        node.Attribute.Add(Integer("output_width", roi.Width));
        node.Attribute.Add(Integer("sampling_ratio", roi.SamplingRatio));
        node.Attribute.Add(Label("mode", roi.Maximum ? "max" : "avg"));
        node.Attribute.Add(Label("coordinate_transformation_mode", roi.HalfPixel ? "half_pixel" : "output_half_pixel"));
    }
}
