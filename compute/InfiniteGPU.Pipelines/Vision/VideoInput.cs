using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using OpenCvSharp;
using SkiaSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Decode a local container inside the offline worker. No URL or demuxer option comes from the request.</summary>
internal static class VideoInput
{
    internal static Tensor Sample(StageContext stage, int frames, int resolution)
    {
        using var scope = NewDisposeScope();
        Tensor? result = null;
        Visit(stage, frames, resolution, FrameSampling.Uniform, (image, first, count) =>
        {
            result ??= empty(frames, 3, resolution, resolution, ScalarType.Float32).MoveToOuterDisposeScope();
            result.narrow(0, first, count).copy_(image);
        });
        return (result ?? throw new InvalidDataException("No video frames.")).MoveToOuterDisposeScope();
    }

    /// <summary>Decode each distinct source frame once. The receiver consumes a borrowed image
    /// and a contiguous interval on the sampled timeline, including any repeated final frame.</summary>
    internal static void Visit(StageContext stage, int frames, int resolution, FrameSampling sampling,
        Action<Tensor, int, int> receive)
    {
        using var video = Open(stage);
        const string videoConfig = "video_preprocessor_config.json";
        var settings = File.Exists(Path.Combine(stage.Model, videoConfig))
            ? Configuration.Read<ImageSettings>(stage.Model, videoConfig) : null;
        var processor = new ImageProcessor(stage, settings);
        int length = video.FrameCount;
        int Source(int i) => sampling == FrameSampling.First ? Math.Min(i, length - 1) : (int)((long)i * length / frames);
        Read(stage, video, frames, Source, (image, first, count) => receive(processor.Process(image, resolution), first, count));
    }

    /// <summary>A middle worker owns one contiguous interval. The worker that consumes all
    /// intervals verifies coverage before reducing or returning any time-ordered output.</summary>
    internal static void VisitIntervals(StageContext stage, int frames, int resolution, FrameSampling sampling,
        bool complete, ActivationLimit frameLimit, Action<Tensor, int, int> receive)
    {
        int next = stage.First || complete ? 0 : -1;
        if (stage.First) Visit(stage, frames, resolution, sampling, Process);
        else
        {
            using var input = new ActivationStream(stage, false);
            while (!input.End)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                using var scope = NewDisposeScope();
                var frame = input.ReadBounded(frameLimit, ActivationLimit.Integers(2));
                if (frame[1].dtype != ScalarType.Int32 || frame[1].shape is not [2])
                    throw new InvalidDataException("Missing video timeline.");
                var time = MemoryMarshal.Cast<byte, int>(frame[1].bytes);
                Process(frame[0], time[0], time[1]);
            }
        }
        if (next <= 0 || (stage.First || complete) && next != frames)
            throw new InvalidDataException("Incomplete video sequence.");

        void Process(Tensor image, int first, int count)
        {
            if (first < 0 || count < 1 || first > frames - count || next >= 0 && first != next)
                throw new InvalidDataException("Invalid or reordered video frames.");
            next = first + count;
            receive(image, first, count);
        }
    }

    internal static VideoCapture Open(StageContext stage)
    {
        string path = Path.Combine(stage.Directory, "input.video");
        using (var stream = File.OpenRead(path))
        {
            Span<byte> header = stackalloc byte[12];
            stream.ReadExactly(header);
            if (stream.Length > (long)stage.Limits.MaxVideoMiB << 20 ||
                !(header[4..8].SequenceEqual("ftyp"u8) || header[..4].SequenceEqual(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }) ||
                  header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("AVI "u8)))
                throw new InvalidDataException("Invalid video container or video exceeds server policy.");
        }
        var video = new VideoCapture(path, VideoCaptureAPIs.FFMPEG);
        try
        {
            if (!video.IsOpened() || video.FrameWidth < 1 || video.FrameHeight < 1 ||
                (long)video.FrameWidth * video.FrameHeight > stage.Limits.SourcePixels)
                throw new InvalidDataException("Unsupported video or frame resolution.");
            if (video.FrameCount <= 0 || video.FrameCount > stage.Limits.MaxVideoFrames)
                throw new InvalidDataException("Missing video frame count or input exceeds MaxVideoFrames.");
            return video;
        }
        catch
        {
            video.Dispose();
            throw;
        }
    }

    /// <summary>Assemble only the current temporal patch. Sampling indices and the timestamp
    /// convention belong to the checkpoint. The callback borrows the pixel buffer.</summary>
    internal static void Temporal(StageContext stage, VideoCapture source, ImageProcessor processor, int samples,
        int temporal, int patch, int height, int width, Func<int, int> index, Func<int, int, int> tenths,
        Action<Tensor, HybridVisionGrid> consume, int? padMinimum = null)
    {
        if (samples < 1 || temporal < 1 || patch < 1 || height < 1 || width < 1 ||
            height % patch != 0 || width % patch != 0 || Math.Max(height, width) > stage.Limits.MaxImageSide ||
            (long)height * width > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Invalid temporal patch dimensions.");
        using var scope = NewDisposeScope();
        int count = 1 + (samples - 1) / temporal;
        var pixels = empty([temporal, 3, height, width], ScalarType.Float32);
        Read(stage, source, samples, index, (image, first, repeats) =>
        {
            var normalized = processor.Process(image, width, targetHeight: height, padMinimum: padMinimum);
            for (int i = first; i < first + repeats; ++i)
            {
                int row = i % temporal;
                bool last = i + 1 == samples;
                pixels.narrow(0, row, last ? temporal - row : 1).copy_(normalized);
                if (!last && row + 1 != temporal) continue;
                consume(pixels, new(height / patch, width / patch, i / temporal, count, tenths(index(i - row), index(i))));
            }
        });
    }

    internal static void Read(StageContext stage, VideoCapture video, int frames, Func<int, int> source,
        Action<SKBitmap, int, int> receive)
    {
        if (frames < 1 || frames > stage.Limits.MaxVideoFrames)
            throw new InvalidDataException("Video sampling exceeds MaxVideoFrames.");
        using var frame = new Mat();
        using var rgba = new SKBitmap(new SKImageInfo(video.FrameWidth, video.FrameHeight,
            SKColorType.Rgba8888, SKAlphaType.Unpremul));
        using var pixels = Mat.FromPixelData(rgba.Height, rgba.Width, MatType.CV_8UC4, rgba.GetPixels(), rgba.RowBytes);
        int previous = -1;
        for (int i = 0; i < frames;)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            int index = source(i);
            if (index <= previous || index >= video.FrameCount) throw new InvalidDataException("Invalid video timeline.");
            int next = i + 1;
            while (next < frames && source(next) == index) ++next;
            if (index > previous + 1 && !video.Set(VideoCaptureProperties.PosFrames, index))
                throw new InvalidDataException("Video timeline is not seekable.");
            if (!video.Read(frame) || frame.Width != rgba.Width || frame.Height != rgba.Height || frame.Channels() != 3)
                throw new InvalidDataException("Missing or incompatible frame.");
            Cv2.CvtColor(frame, pixels, ColorConversionCodes.BGR2RGBA);
            receive(rgba, i, next - i);
            previous = index;
            i = next;
        }
    }
}
