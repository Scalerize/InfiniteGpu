using System;
using System.IO;
using System.Threading;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Media;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;
using OpenCvSharp;

namespace InfiniteGPU.Desktop.Services.Inference;

internal static class MediaTensor
{
    internal static NamedOnnxValue Decode(string name, byte[] payload, string format, ValueInfoProto? declaration,
        int maximum, CancellationToken ct)
    {
        if (format is "mp4" or "m4v" or "mov" or "avi" or "mkv" or "webm" or "wmv" or "mpg" or "mpeg" or "gifv" or "gif")
            return Video(name, payload, format, maximum, ct);
        if (format is not ("png" or "apng" or "jpg" or "jpeg" or "webp" or "bmp" or "tiff" or "tif"))
            throw new NotSupportedException("Unsupported tensor input format.");

        var dims = declaration?.Type?.TensorType?.Shape?.Dim;
        int channels = dims is { Count: 4 } && dims[1].DimValue is 1 or 3 or 4
            ? (int)dims[1].DimValue : format is "png" or "apng" or "webp" or "tiff" or "tif" ? 4 : 3;
        var (width, height) = ImageBounds.Read(payload, format, maximum);
        using var image = Cv2.ImDecode(payload, ImreadModes.Unchanged);
        if (image.Empty() || image.Width != width || image.Height != height) throw Invalid();
        int length = FrameLength(image.Width, image.Height, channels, maximum);
        var data = GC.AllocateUninitializedArray<float>(length);
        if (image.Depth() == MatType.CV_16U)
        {
            using var converted = new Mat();
            image.ConvertTo(converted, MatType.CV_8U, 1d / 257);
            Read(converted, channels, data, ct);
        }
        else Read(image, channels, data, ct);
        return NamedOnnxValue.CreateFromTensor(name,
            new DenseTensor<float>(data, [1, channels, image.Height, image.Width]));
    }

    private static int FrameLength(int width, int height, int channels, int maximum)
    {
        if (width <= 0 || height <= 0 || (long)width * height > maximum / sizeof(float) / channels)
            throw TensorCodec.Oversize();
        return width * height * channels;
    }

    private static void Read(Mat frame, int channels, Span<float> output, CancellationToken ct)
    {
        if (!frame.IsContinuous() || frame.Depth() != MatType.CV_8U) throw Invalid();
        int pixels = frame.Height * frame.Width;
        int sourceChannels = frame.Channels();
        if (sourceChannels is not (1 or 3 or 4)) throw Invalid();
        var input = frame.AsSpan<byte>();
        if (input.Length != pixels * sourceChannels) throw Invalid();

        for (int i = 0, offset = 0; i < pixels; i++, offset += sourceChannels)
        {
            if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
            byte b = input[offset];
            byte g = sourceChannels == 1 ? b : input[offset + 1];
            byte r = sourceChannels == 1 ? b : input[offset + 2];
            if (channels == 1)
            {
                output[i] = (0.299f * r + 0.587f * g + 0.114f * b) / 255f;
                continue;
            }
            output[i] = r / 255f;
            output[pixels + i] = g / 255f;
            output[2 * pixels + i] = b / 255f;
            if (channels == 4) output[3 * pixels + i] = sourceChannels == 4 ? input[offset + 3] / 255f : 1f;
        }
        GC.KeepAlive(frame);
    }

    private static NamedOnnxValue Video(string name, byte[] payload, string format, int maximum, CancellationToken ct)
    {
        if (!IsVideo(payload, format)) throw Invalid();
        if (format == "gif") ImageBounds.Read(payload, format, maximum);
        var path = Path.Combine(Path.GetTempPath(), $"infinitegpu-{Guid.NewGuid():N}.{format}");
        try
        {
            File.WriteAllBytes(path, payload);
            using var capture = new VideoCapture(path, VideoCaptureAPIs.FFMPEG);
            if (!capture.IsOpened()) throw Invalid();
            int width = capture.FrameWidth, height = capture.FrameHeight;
            int length = FrameLength(width, height, 3, maximum);
            int limit = maximum / sizeof(float) / length;
            using var frame = new Mat();
            int count = 0;
            float[] data = [];
            while (capture.Read(frame) && !frame.Empty())
            {
                ct.ThrowIfCancellationRequested();
                if (frame.Width != width || frame.Height != height || count >= limit) throw Invalid();
                if (count * length >= data.Length)
                    Array.Resize(ref data, Math.Min(Math.Max(1, count * 2), limit) * length);
                Read(frame, 3, data.AsSpan(count * length, length), ct);
                count++;
            }
            if (count == 0) throw Invalid();
            return NamedOnnxValue.CreateFromTensor(name,
                new DenseTensor<float>(data.AsMemory(0, count * length), [count, 3, height, width]));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Only local binary containers. Reject manifests and text-based streaming playlists.
    private static bool IsVideo(ReadOnlySpan<byte> bytes, string format) => bytes.Length >= 12 && (format switch
    {
        "mp4" or "m4v" or "mov" or "gifv" => bytes[4..8].SequenceEqual("ftyp"u8),
        "avi" => bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("AVI "u8),
        "gif" => bytes.StartsWith("GIF89a"u8) || bytes.StartsWith("GIF87a"u8),
        "mkv" or "webm" => bytes[..4].SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }),
        "wmv" => bytes[..4].SequenceEqual(new byte[] { 0x30, 0x26, 0xB2, 0x75 }),
        "mpg" or "mpeg" => bytes[..4].SequenceEqual(new byte[] { 0, 0, 1, 0xBA }),
        _ => false
    });

    internal static byte[] Encode(object data, int[] shape, string format, int maximum, CancellationToken ct)
    {
        if (shape.Length == 4 && shape[0] == 1) shape = shape[1..];
        if (shape.Length == 2) shape = [1, .. shape];
        if (shape.Length != 3 || data is not Array values || TensorCodec.Count(shape) != values.Length) throw Invalid();
        bool planar = shape[0] is 1 or 3 or 4;
        int channels = planar ? shape[0] : shape[2];
        if (channels is not (1 or 3 or 4)) throw Invalid();
        int width = shape[planar ? 2 : 1], height = shape[planar ? 1 : 0];
        var pixels = GC.AllocateUninitializedArray<byte>(FrameLength(width, height, channels, maximum));
        FillFrame(data, pixels, 0, channels, planar, ct);
        using var image = Mat.FromPixelData(height, width, MatType.CV_8UC(channels), pixels);
        if (!Cv2.ImEncode("." + format, image, out var result) || result.Length > maximum) throw Invalid();
        return result;
    }

    /// <summary>The frame axis is first, after an optional unit batch. Time is never a batch of independent jobs.</summary>
    internal static byte[] EncodeVideo(object data, int[] shape, int maximum, CancellationToken ct)
    {
        if (shape.Length == 5 && shape[0] == 1) shape = shape[1..];
        if (shape is not [> 0, 3, > 0, > 0] || data is not Array values || TensorCodec.Count(shape) != values.Length)
            throw Invalid();
        int frames = shape[0], height = shape[2], width = shape[3];
        int length = FrameLength(width, height, 3, maximum);
        var path = Path.Combine(Path.GetTempPath(), $"infinitegpu-{Guid.NewGuid():N}.mp4");
        try
        {
            Mp4Frames.Write(path, width, height, frames, PipelineRuntimeLimits.DefaultFramesPerSecond,
                maximum, ct, (frame, buffer) => FillFrame(data, buffer, checked(frame * length), 3, true, ct));
            return File.ReadAllBytes(path);
        }
        finally { File.Delete(path); }
    }

    private static void FillFrame(object data, Span<byte> pixels, int offset, int channels, bool planar, CancellationToken ct)
    {
        int area = pixels.Length / channels;
        for (int i = 0; i < area; i++)
        {
            if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
            for (int c = 0; c < channels; c++)
            {
                int source = channels > 1 && c < 3 ? 2 - c : c;
                int index = offset + (planar ? source * area + i : i * channels + source);
                pixels[i * channels + c] = data switch
                {
                    byte[] a => a[index],
                    float[] a => Scale(a[index]),
                    double[] a => Scale((float)a[index]),
                    Float16[] a => Scale((float)a[index]),
                    BFloat16[] a => Scale((float)a[index]),
                    _ => throw Invalid()
                };
            }
        }

        static byte Scale(float value) => float.IsFinite(value)
            ? (byte)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f) : throw Invalid();
    }

    private static InvalidDataException Invalid() =>
        new("Invalid image or video, unsupported pixel layout or media size limit exceeded.");
}
