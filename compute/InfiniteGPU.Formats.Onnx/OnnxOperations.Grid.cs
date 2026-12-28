using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static PortableOperation? ReadGrid(NodeProto node, OperationKind kind, long opset,
        int inputRank, TensorProto? staticSize)
    {
        if (node.Input is not [{ Length: > 0 }, { Length: > 0 }] ||
            node.Output is not [{ Length: > 0 }] || Integer(node, "align_corners", 0) is not (0 or 1))
            return null;
        bool align = Integer(node, "align_corners", 0) == 1;
        if (kind == OperationKind.AffineGrid)
        {
            if (inputRank != 3 || !Accepts(node, "align_corners") ||
                staticSize is not { DataType: (int)TensorProto.Types.DataType.Int64 } ||
                staticSize.Name != node.Input[1] || IndexVector(staticSize, 5) is not { Length: 4 or 5 } size ||
                size.Any(x => x is < 1 or > int.MaxValue) || align && size.AsSpan(2).Contains(1L))
                return null;
            return new AffineGrid(size, align);
        }

        if (staticSize != null || inputRank is not (4 or 5) || opset < 20 && inputRank != 4 ||
            !Accepts(node, "align_corners", "mode", "padding_mode")) return null;
        GridInterpolation? interpolation = node.Attribute.FirstOrDefault(a => a.Name == "mode")?.S.ToStringUtf8() switch
        {
            null => GridInterpolation.Linear,
            "bilinear" when opset < 20 => GridInterpolation.Linear,
            "linear" when opset >= 20 => GridInterpolation.Linear,
            "bicubic" when opset < 20 => GridInterpolation.Cubic,
            "cubic" when opset >= 20 && inputRank == 4 => GridInterpolation.Cubic,
            "nearest" => GridInterpolation.Nearest,
            _ => null
        };
        GridPadding? padding = node.Attribute.FirstOrDefault(a => a.Name == "padding_mode")?.S.ToStringUtf8() switch
        {
            null or "zeros" => GridPadding.Zeros,
            "border" => GridPadding.Border,
            "reflection" => GridPadding.Reflection,
            _ => null
        };
        return interpolation.HasValue && padding.HasValue
            ? new GridSampling(inputRank, interpolation.Value, padding.Value, align) : null;
    }
}
