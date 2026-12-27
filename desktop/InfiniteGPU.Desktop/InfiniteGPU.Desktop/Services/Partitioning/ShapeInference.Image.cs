using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class ShapeInference
{
    // ONNX ImageDecoder-20 has an HWC uint8 output. The file's encoded byte count
    // and the graph's shape annotation are both insufficient to bound the raster.
    internal static readonly (OperatorKey, ShapeBinding) DecodeImage =
        (new("", "ImageDecoder", ImageDecoderPlan.MinimumOpset), new(Image, DecodeCost));

    private static TensorLayout Image(in ShapeCall call, int index, TensorLayout? declaration)
    {
        if (index != 0 || call.Input(0) is not { ElementType: 2, Dimensions.Length: 1, EncodedImage: { } image })
            throw ImageDecoderPlan.Unsupported();
        int channels = ImageDecoderPlan.Format(call.Node) == DecodedPixels.Grayscale ? 1 : 3;
        return new(2, [image.Height, image.Width, channels]);
    }

    private static OperatorCost DecodeCost(ShapeCall call)
    {
        var stream = call.Input(0);
        long pixels = stream.EncodedImage!.Value.Pixels;
        // Hold the original feed and the decoded private port until ORT has copied
        // all public outputs. Include codec input, component planes, scratch rows and
        // the BGR conversion in addition to the graph's ordinary activation cost.
        return new(checked((1L << 20) + stream.ByteCount + pixels * 64), stream.ByteCount + pixels * 3);
    }
}
