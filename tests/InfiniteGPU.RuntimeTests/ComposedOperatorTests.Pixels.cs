using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx.Graph;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;
using Onnx;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class ComposedOperatorTests
{
    [Fact]
    public void ImageDecoderBindsTheOriginalByteStreamAndReturnsPackedPixels()
    {
        var proof = new SignatureEvidence();
        var schema = LibrarySchemas.Standard.Onnx(new("", "ImageDecoder", 20))!;
        proof.Verify(schema, () =>
        {
            byte[] data = [.. "P6\n# samples\n3 2\n255\n"u8, 255, 0, 0, 0, 255, 0, 0, 0, 255,
                100, 100, 100, 255, 255, 255, 0, 0, 0];
            var node = new NodeProto { OpType = "ImageDecoder", Input = { "stream" }, Output = { "image" } };
            var model = new ModelProto
            {
                IrVersion = 9, OpsetImport = { new OperatorSetIdProto { Version = 20 } },
                Graph = new GraphProto
                {
                    Name = "image", Node = { node }, Input = { Port("stream", 2, data.Length) },
                    Output = { Port("image", 2, 2, 3, 1) }
                }
            };
            node.Attribute.Add(Text("pixel_format", "Grayscale"));
            var plan = Assert.IsType<ImageDecoderPlan>(ImageDecoderPlan.Create(model, default));
            Assert.Contains("stream", plan.Streams);
            var format = ImageDecoderPlan.Format(node);
            var extent = ImageBounds.Encoded(data);
            Assert.True(ImageBounds.TryReadPixels(data, extent, format, out var output));
            Assert.Equal(new byte[] { 76, 150, 29, 100, 255, 0 }, output);
            proof.Pixels(schema, data, output, extent.Width, extent.Height, format);
            Assert.False(ImageBounds.TryReadPixels(data.AsSpan(0, data.Length - 1), extent, format, out _));
            Assert.Throws<InvalidDataException>(() => ImageBounds.TryReadPixels(data, new(3, 1), format, out _));
            byte[] gray = [.. "P5\n2 1\n255\n"u8, 10, 255];
            Assert.True(ImageBounds.TryReadPixels(gray, new(2, 1), DecodedPixels.Rgb, out var rgb));
            Assert.Equal(new byte[] { 10, 10, 10, 255, 255, 255 }, rgb);
        });
        proof.Complete(nameof(ImageDecoderBindsTheOriginalByteStreamAndReturnsPackedPixels));
    }

    [Fact]
    public void PackedColorConversionMatchesEachChannelAtEveryVectorBoundary()
    {
        var random = new Random(429);
        foreach (int width in Enumerable.Range(1, 142).Append(1027))
        {
            byte[] rgb = new byte[width * 3];
            random.NextBytes(rgb);
            byte[] bgr = new byte[width * 3], gray = new byte[width], expanded = new byte[width * 3];
            for (int i = 0; i < width; i++)
            {
                byte r = rgb[3 * i], g = rgb[3 * i + 1], b = rgb[3 * i + 2];
                bgr[3 * i] = b;
                bgr[3 * i + 1] = g;
                bgr[3 * i + 2] = r;
                gray[i] = (byte)((19595 * r + 38470 * g + 7471 * b + 32768) >> 16);
                expanded.AsSpan(3 * i, 3).Fill(gray[i]);
            }
            Assert.Equal(bgr, RasterPixels.Convert(rgb, width, 1, DecodedPixels.Rgb, DecodedPixels.Bgr));
            Assert.Equal(rgb, RasterPixels.Convert(bgr, width, 1, DecodedPixels.Bgr, DecodedPixels.Rgb));
            Assert.Equal(gray, RasterPixels.Convert(rgb, width, 1, DecodedPixels.Rgb, DecodedPixels.Grayscale));
            Assert.Equal(gray, RasterPixels.Convert(bgr, width, 1, DecodedPixels.Bgr, DecodedPixels.Grayscale));
            Assert.Equal(expanded, RasterPixels.Convert(gray, width, 1, DecodedPixels.Grayscale, DecodedPixels.Rgb));
        }
    }
}
