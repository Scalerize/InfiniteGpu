using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

internal static class VideoChecks
{
    internal static void VerifyGenerated(string path, PipelineRuntimeLimits limits)
    {
        using var video = new OpenCvSharp.VideoCapture(path, OpenCvSharp.VideoCaptureAPIs.FFMPEG);
        if (!video.IsOpened() || Math.Abs(video.Fps - limits.DiffusionFramesPerSecond) > .001)
            throw new InvalidDataException("Output video cannot be decoded at the requested frame rate.");
        int frames = 0;
        using var frame = new OpenCvSharp.Mat();
        var hashes = new HashSet<string>();
        while (video.Read(frame))
        {
            if (frame.Width != limits.DiffusionVideoWidth || frame.Height != limits.DiffusionVideoHeight ||
                frame.Channels() != 3 || !frame.IsContinuous()) throw new InvalidDataException("Frame layout mismatch.");
            hashes.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(frame.AsSpan<byte>())));
            frames++;
        }
        if (frames != limits.DiffusionVideoFrames || hashes.Count < Math.Min(2, frames))
            throw new InvalidDataException("Missing frames or still image.");
        Console.WriteLine($"Decoded MP4 {video.FrameWidth}x{video.FrameHeight}, {frames} frames ({hashes.Count} unique), {video.Fps} fps.");
    }

    internal static void Run(string file)
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-VideoCheck-");
        try
        {
            VideoFixture.Create(file);
            File.Copy(file, Path.Combine(temp.FullName, "input.video"));
            File.WriteAllBytes(Path.Combine(temp.FullName, "model.safetensors"), [2, 0, 0, 0, 0, 0, 0, 0, 123, 125]);
            using var scope = NewDisposeScope();
            using var weights = new ModelWeights(new SafeTensorArchive(temp.FullName), CancellationToken.None);
            var job = new PipelineJob("test/video", "", "video-classification", 0, [], [], 0, "");
            var context = new StageContext(temp.FullName, temp.FullName, weights, new PipelineParameters(job, []), new(), CancellationToken.None);
            var input = VideoInput.Sample(context, 8, 224);
            if (!input.shape.SequenceEqual([8L, 3, 224, 224]) || input[0, 0, 112, 28].item<float>() < .5f ||
                input[7, 0, 112, 28].item<float>() > -.5f) throw new InvalidDataException("Frames are out of sequence.");
            Console.WriteLine("PASS MP4 decoding, uniform sampling, channel normalization and temporal order.");
        }
        finally { temp.Delete(true); }
    }
}
