using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static QuantizedProduct? QuantizedProductCall(NodeProto node, OperationKind kind, int inputRank)
    {
        bool rescale = kind is OperationKind.QLinearMatMul or OperationKind.QLinearConv;
        bool spatial = kind is OperationKind.QLinearConv or OperationKind.ConvInteger;
        if (node.Output[0].Length == 0 || !spatial && (node.Attribute.Count != 0 || inputRank is < 2 or > 32))
            return null;
        if (rescale)
        {
            if (node.Input.Count < 8 || node.Input.Count > (spatial ? 9 : 8) ||
                node.Input.Take(8).Any(string.IsNullOrEmpty)) return null;
        }
        else if (node.Input.Count is < 2 or > 4 || node.Input[0].Length == 0 || node.Input[1].Length == 0)
            return null;
        bool bias = node.Input.Count == 9 && node.Input[8].Length != 0;
        var kernel = spatial ? ConvolutionCall(node, inputRank, bias ? 3 : 2, false) as Convolution : null;
        if (spatial && kernel == null) return null;
        return new(kind, kernel, rescale || node.Input.Count >= 3 && node.Input[2].Length > 0,
            rescale || node.Input.Count == 4 && node.Input[3].Length > 0);
    }


    private static LinearQuantization? Quantization(NodeProto node, LibrarySchema schema, int rank, bool encode)
    {
        if (rank is < 0 or > 32 || node.Input.Count is < 2 or > 3 || string.IsNullOrEmpty(node.Input[0]) ||
            string.IsNullOrEmpty(node.Input[1]) || string.IsNullOrEmpty(node.Output[0]) ||
            !Accepts(node, "axis", "block_size", "saturate", "precision", "output_dtype") ||
            node.Attribute.Any(a => !schema.Attributes.Any(p => p.Name == a.Name)) ||
            Integer(node, "block_size", 0) != 0 || Integer(node, "saturate", 1) is not (0 or 1) ||
            Integer(node, "precision", 0) is not (0 or 1)) return null;

        bool hasZeroPoint = node.Input.Count == 3 && node.Input[2].Length > 0;
        long output = Integer(node, "output_dtype", 0);
        if (encode ? output is not (0 or (long)ScalarType.UInt8 or (long)ScalarType.Int8) :
            output is not (0 or (long)ScalarType.Float32)) return null;
        long axis = Integer(node, "axis", 1);
        if (node.Attribute.Any(a => a.Name == "axis") && (axis < -rank || axis >= rank)) return null;
        return new(encode, hasZeroPoint, schema.Since >= 13 ? (int)axis : null, (ScalarType)output);
    }
}
