using System.Globalization;
using System.Runtime.CompilerServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using InfiniteGPU.Desktop.Services.Inference;
using OpenCvSharp;

namespace InfiniteGPU.Inference.Worker;

/// <summary>Loaded only after the AppContainer, Job, CPU placement and shape checks.
/// Fixed codecs read verified memory buffers. No filenames or user-selected plugins.</summary>
internal static class ImageDecoderRuntime
{
    static ImageDecoderRuntime()
    {
        // Additional process limits for the native decoder, independent of graph attributes.
        Set("OPENCV_IO_MAX_IMAGE_WIDTH", ImageBounds.MaxSide);
        Set("OPENCV_IO_MAX_IMAGE_HEIGHT", ImageBounds.MaxSide);
        Set("OPENCV_IO_MAX_IMAGE_PIXELS", ImageBounds.MaxPixels);

        static void Set(string key, int value) =>
            Environment.SetEnvironmentVariable(key, value.ToString(CultureInfo.InvariantCulture));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static byte[] Decode(ReadOnlySpan<byte> source, RasterExtent expected, DecodedPixels format)
    {
        Cv2.SetNumThreads(1);
        using var image = Cv2.ImDecode(source, ImreadModes.Color | ImreadModes.IgnoreOrientation);
        if (image.Empty()) return [];
        if (image.Width != expected.Width || image.Height != expected.Height ||
            image.Type() != MatType.CV_8UC3 || !image.IsContinuous())
            throw new InvalidDataException("A native image disagrees with its admitted dimensions.");

        var bgr = image.AsSpan<byte>();
        var pixels = RasterPixels.Convert(bgr, expected.Width, expected.Height, DecodedPixels.Bgr, format);
        GC.KeepAlive(image);
        return pixels;
    }
}
