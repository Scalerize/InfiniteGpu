using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static bool IsDecoder(LibrarySchema schema) =>
        schema is { Domain: "", Since: 20, Name: "ImageDecoder", Deprecated: false, WritesState: false } &&
        ReferenceEquals(schema, LibrarySchemas.Standard.Onnx(new("", schema.Name, 20)));

    public static DecodedPixels? BindPixels(NodeProto node)
    {
        if (node.Domain is not ("" or "ai.onnx") || node.OpType != "ImageDecoder" ||
            node.Input is not [{ Length: > 0 }] || node.Output is not [{ Length: > 0 }]) return null;
        if (node.Input[0] == node.Output[0]) return null;
        if (node.Attribute.Count == 0) return DecodedPixels.Rgb;
        if (node.Attribute is not [{ Name: "pixel_format", RefAttrName: "", HasS: true,
            Type: AttributeProto.Types.AttributeType.String } format])
            return null;
        var value = format.S.Span;
        return value.SequenceEqual("RGB"u8) ? DecodedPixels.Rgb :
            value.SequenceEqual("BGR"u8) ? DecodedPixels.Bgr :
            value.SequenceEqual("Grayscale"u8) ? DecodedPixels.Grayscale : null;
    }
}
