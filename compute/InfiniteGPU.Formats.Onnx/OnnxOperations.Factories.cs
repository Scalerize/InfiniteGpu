using System.Buffers.Binary;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static PortableOperation? ReadFactory(NodeProto node, OperationKind kind, int revision,
        int rank, TensorProto? parameter)
    {
        if (node.Output is not [{ Length: > 0 }] || node.Input.Any(string.IsNullOrEmpty)) return null;
        switch (kind)
        {
            case OperationKind.EyeLike:
                if (rank != 2 || parameter != null || node.Input.Count != 1 || !Accepts(node, "k", "dtype"))
                    return null;
                long offset = Integer(node, "k", 0);
                if (offset is < -int.MaxValue or > int.MaxValue) return null;
                if (node.Attribute.All(a => a.Name != "dtype")) return new IdentityMatrix(offset);
                long dtype = Integer(node, "dtype", 0);
                return dtype is (int)ScalarType.Float32 or (int)ScalarType.Int64
                    ? new IdentityMatrix(offset, (ScalarType)dtype) : null;

            case OperationKind.OneHot:
                if (rank is < 1 or >= 32 || node.Input.Count != 3 || !Accepts(node, "axis") ||
                    parameter is not { DataType: (int)ScalarType.Int64 } || parameter.Name != node.Input[1] ||
                    IndexVector(parameter, 1, scalar: parameter.Dims.Count == 0) is not [var depth] ||
                    depth is < 1 or > int.MaxValue)
                    return null;
                long axis = Integer(node, "axis", -1);
                if (axis < -rank - 1 || axis > rank) return null;
                return new CategoryIndicator(depth, axis,
                    revision < 11 ? LabelPolicy.IgnoreNegative : LabelPolicy.WrapNegative);

            case OperationKind.ConstantOfShape:
                if (rank != 1 || node.Input.Count != 1 ||
                    parameter is not { DataType: (int)ScalarType.Int64 } || parameter.Name != node.Input[0] ||
                    IndexVector(parameter) is not { } shape || shape.Any(d => d is < 1 or > int.MaxValue))
                    return null;
                if (node.Attribute.Count == 0) return new DenseFill(shape, 0f);
                if (node.Attribute is not [{ Name: "value", RefAttrName.Length: 0,
                    Type: AttributeProto.Types.AttributeType.Tensor, T: { } t }] || t.Dims is not [1] ||
                    t.ExternalData.Count != 0 || t.Segment != null ||
                    t.DataLocation == TensorProto.Types.DataLocation.External) return null;
                if (t.DataType == (int)ScalarType.Int64 && IndexVector(t, 1) is [var integer])
                    return new DenseFill(shape, integer);
                if (t.DataType != (int)ScalarType.Float32 || t.Int32Data.Count != 0 || t.Int64Data.Count != 0 ||
                    t.Uint64Data.Count != 0 || t.DoubleData.Count != 0 || t.StringData.Count != 0) return null;
                float value = (t.FloatData.Count, t.RawData.Length) switch
                {
                    (1, 0) => t.FloatData[0],
                    (0, sizeof(float)) => BinaryPrimitives.ReadSingleLittleEndian(t.RawData.Span),
                    _ => float.NaN
                };
                return float.IsFinite(value) ? new DenseFill(shape, value) : null;
            default:
                return null;
        }
    }
}
