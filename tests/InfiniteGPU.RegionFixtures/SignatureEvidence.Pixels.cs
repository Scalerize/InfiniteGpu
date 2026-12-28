using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;

namespace InfiniteGPU.TestHost;

public sealed partial class SignatureEvidence
{
    public void Pixels(LibrarySchema schema, byte[] input, byte[] pixels, int width, int height, DecodedPixels format)
    {
        if (_ids.Count == 0) return;
        int count = format == DecodedPixels.Grayscale ? 1 : 3;
        if (OnnxOperations.AdapterName(schema) != "Boundary_ImageDecoder" || input.Length == 0 ||
            width <= 0 || height <= 0 || pixels.Length != checked(width * height * count))
            throw new InvalidDataException("A decoded image has no result.");
        Managed(schema, "ManagedCpu", "ImageDecoder", $"UInt8[{input.Length}]",
            $"UInt8[{height},{width},{count}]", writer => writer.Write(pixels));
    }
}
