using System.Globalization;
using System.Runtime.CompilerServices;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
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
        if (bgr.Length != checked(expected.Pixels * 3)) throw new InvalidDataException("Invalid image stride.");
        bool grayscale = format == DecodedPixels.Grayscale;
        var pixels = GC.AllocateUninitializedArray<byte>(grayscale ? checked((int)expected.Pixels) : bgr.Length);
        if (format == DecodedPixels.Bgr) bgr.CopyTo(pixels);
        else
        {
            for (int i = 0, j = 0; i < bgr.Length; i += 3)
            {
                byte r = bgr[i + 2], g = bgr[i + 1], b = bgr[i];
                if (grayscale)
                {
                    // ONNX reference converts decoded RGB to L (BT.601 with 16-bit coefficients).
                    pixels[j++] = (byte)((19595 * r + 38470 * g + 7471 * b + 32768) >> 16);
                }
                else
                {
                    pixels[j++] = r;
                    pixels[j++] = g;
                    pixels[j++] = b;
                }
            }
        }
        GC.KeepAlive(image);
        return pixels;
    }
}
